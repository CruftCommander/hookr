using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using HookR.Core.Compliance;
using HookR.Core.Dedup;
using HookR.Core.Envelope;
using HookR.Core.Routing;
using HookR.Core.Storage;
using HookR.Core.Verification;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace HookR.AspNetCore;

/// <summary>
/// <c>POST /hooks/{source}</c> (plan, Request flow, steps 1-4): read the body once under the source's cap, verify it,
/// answer a Slack URL check, refuse a body that holds a card number, otherwise store it as a CloudEvents envelope with
/// one delivery for each matching subscription, and return <c>202 Accepted</c>. An unknown source and a failed verification get the same empty <c>401</c>, so a caller
/// cannot tell which sources exist; every other error is RFC 9457 Problem Details.
/// </summary>
internal sealed class IngestEndpoint(
    SourceRegistry sources,
    ISubscriptionReader subscriptions,
    IInboxStore inbox,
    ICardDataRejectionStore rejections,
    IngestMetrics metrics,
    TimeProvider timeProvider,
    ILogger<IngestEndpoint> logger)
{
    private const int MaxLoggedSourceLength = 100;
    private const int MaxMediaTypeLength = 100;
    private const string OctetStream = "application/octet-stream";

    public async Task<IResult> HandleAsync(HttpContext context, string sourceName)
    {
        ArgumentNullException.ThrowIfNull(context);
        var correlationId = context.TraceIdentifier;
        var cancellationToken = context.RequestAborted;

        if (!sources.TryGet(sourceName, out var source))
        {
            return Unauthorized(Truncate(sourceName), "UnknownSource", correlationId);
        }

        var body = await ReadBodyAsync(context.Request, source.Options.MaxBodyBytes, cancellationToken).ConfigureAwait(false);
        if (body is null)
        {
            IngestLog.Rejected(logger, source.Name, "BodyTooLarge", correlationId);
            return Results.Problem(
                statusCode: StatusCodes.Status413PayloadTooLarge,
                title: "Payload Too Large",
                detail: "The request body is larger than this source accepts.");
        }

        var request = new WebhookRequest(body, Headers(context.Request), null);
        var result = source.Verifier.Verify(request, source.Secrets);
        if (!result.IsValid)
        {
            return Unauthorized(source.Name, result.Failure!.Value.ToString(), correlationId);
        }

        if (source.Options.Scheme == "slack" && TryReadSlackChallenge(body, out var challenge))
        {
            IngestLog.SlackChallenge(logger, source.Name, correlationId);
            return Results.Text(challenge, "text/plain");
        }

        var receivedAt = timeProvider.GetUtcNow();
        var bodySha256 = SHA256.HashData(body);
        var keys = source.DedupKeys.Extract(request, bodySha256);

        // Before the first payload write: a body holding a card number is never stored (plan, Compliance).
        var card = CardNumberDetector.Scan(body, source.CardDetectionExcludedPaths);
        if (card.Detected)
        {
            await RejectCardDataAsync(source, keys, card, receivedAt, correlationId, cancellationToken).ConfigureAwait(false);
            return Results.StatusCode(StatusCodes.Status202Accepted);
        }

        var inboxEvent = ToInboxEvent(source, request, context.Request.ContentType, receivedAt, bodySha256, keys);

        // One indexed read per event, with no cache (ADR 0008, decision 3). If it fails, nothing is stored and the
        // sender gets a 500, so it sends the event again.
        var candidates = await subscriptions.ListAsync(source.Name, cancellationToken).ConfigureAwait(false);
        var matches = SubscriptionMatcher.Match(
            candidates, inboxEvent.Source, inboxEvent.Type, inboxEvent.DataContentType, inboxEvent.Extensions);
        var accepted = await inbox.AcceptAsync(inboxEvent, matches, cancellationToken).ConfigureAwait(false);
        IngestLog.Stored(logger, accepted == AcceptResult.Accepted ? "accepted" : "duplicate", source.Name, inboxEvent.Id, correlationId);
        return Results.StatusCode(StatusCodes.Status202Accepted);
    }

    private IResult Unauthorized(string source, string reason, string correlationId)
    {
        IngestLog.Rejected(logger, source, reason, correlationId);
        return Results.StatusCode(StatusCodes.Status401Unauthorized);
    }

    /// <summary>Reads the whole body, or returns null as soon as it passes the cap, before any verifier sees it.</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, long maxBytes, CancellationToken cancellationToken)
    {
        if (request.ContentLength > maxBytes)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            int read;
            while ((read = await request.Body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > maxBytes)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        return buffer.ToArray();
    }

    // Header names are case-insensitive; a repeated header is joined with commas, as HTTP allows.
    private static Dictionary<string, string> Headers(HttpRequest request) =>
        request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);

    // Slack's Events API checks a new URL with a signed url_verification body and expects its challenge back
    // (plan, Non-goals: one of the only replies HookR sends on its own).
    private static bool TryReadSlackChallenge(byte[] body, out string challenge)
    {
        challenge = string.Empty;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("type", out var type) && type.ValueEquals("url_verification")
                && root.TryGetProperty("challenge", out var value) && value.ValueKind == JsonValueKind.String)
            {
                challenge = value.GetString()!;
                return true;
            }
        }
        catch (JsonException)
        {
            // Slash commands and interactivity are form-encoded; they are ordinary events.
        }

        return false;
    }

    private async Task RejectCardDataAsync(
        Source source,
        DedupKeys keys,
        CardDetectionResult card,
        DateTimeOffset rejectedAt,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var rejection = new CardDataRejection(
            Guid.CreateVersion7(rejectedAt),
            source.Name,
            keys.Primary.StartsWith(DedupKeys.BodyHashPrefix, StringComparison.Ordinal) ? null : keys.Primary,
            keys.Primary,
            card.FieldPath!,
            card.ReasonCode!,
            rejectedAt);
        await rejections.RecordAsync(rejection, cancellationToken).ConfigureAwait(false);
        metrics.CardDataRejected(source.Name);
        IngestLog.CardDataRejected(logger, source.Name, card.FieldPath!, rejection.Id, correlationId);
    }

    private InboxEvent ToInboxEvent(
        Source source,
        WebhookRequest request,
        string? contentType,
        DateTimeOffset receivedAt,
        byte[] bodySha256,
        DedupKeys keys)
    {
        var envelope = EnvelopeFactory.Create(
            Guid.CreateVersion7(receivedAt),
            source.Name,
            source.Metadata.Read(request),
            receivedAt,
            MediaType(contentType),
            Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity ? activity.Id : null,
            source.ResourceVersionPath?.ReadScalar(request.Body),
            request.Body);
        var subjectValues = source.SubjectKeyPaths.Select(path => path.ReadScalar(request.Body)).OfType<string>().ToList();

        return new InboxEvent(
            envelope.Id,
            source.Name,
            keys.Primary,
            bodySha256,
            receivedAt,
            CloudEventEnvelope.SchemaVersion,
            envelope.Type,
            envelope.Subject,
            envelope.Time,
            envelope.DataContentType,
            envelope.Extensions,
            envelope.Data)
        {
            SecondaryDedupKey = keys.Secondary,
            SubjectKeys = subjectValues.Count == 0 ? [] : sources.SubjectKeyHasher!.Hash(subjectValues),
        };
    }

    private static string MediaType(string? contentType) =>
        MediaTypeHeaderValue.TryParse(contentType, out var parsed) && parsed.MediaType.Length <= MaxMediaTypeLength
            ? parsed.MediaType.ToString()
            : OctetStream;

    private static string Truncate(string value) =>
        value.Length <= MaxLoggedSourceLength ? value : value[..MaxLoggedSourceLength];
}
