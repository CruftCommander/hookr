using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using HookR.Core.Storage;
using HookR.Core.Verification;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace HookR.AspNetCore;

/// <summary>
/// <c>POST /hooks/{source}</c> (plan, Request flow, steps 1-4): read the body once under the source's cap, verify it,
/// answer a Slack URL check, otherwise store it and return <c>202 Accepted</c>. An unknown source and a failed
/// verification get the same empty <c>401</c>, so a caller cannot tell which sources exist.
/// </summary>
internal sealed class IngestEndpoint(SourceRegistry sources, IInboxStore inbox, TimeProvider timeProvider, ILogger<IngestEndpoint> logger)
{
    /// <summary>Envelope schema version written with each row; M3c-03 defines the envelope.</summary>
    internal const int EnvelopeVersion = 1;

    private const int MaxLoggedSourceLength = 100;
    private const int MaxDedupKeyLength = 200;
    private const int MaxMediaTypeLength = 100;
    private const string OctetStream = "application/octet-stream";

    // TODO(M3c-02): placeholder dedup keys. A provider id header when the scheme has one, otherwise the body hash.
    private static readonly Dictionary<string, string> DeliveryIdHeaders = new(StringComparer.Ordinal)
    {
        ["github"] = "X-GitHub-Delivery",
        ["shopify"] = "X-Shopify-Webhook-Id",
        ["standard-webhooks"] = "webhook-id",
    };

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
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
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

        var inboxEvent = ToInboxEvent(source, body, request.Headers, context.Request.ContentType);
        var accepted = await inbox.AcceptAsync(inboxEvent, [], cancellationToken).ConfigureAwait(false);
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

    private InboxEvent ToInboxEvent(Source source, byte[] body, IReadOnlyDictionary<string, string> headers, string? contentType)
    {
        var receivedAt = timeProvider.GetUtcNow();
        var bodySha256 = SHA256.HashData(body);
        return new InboxEvent(
            Guid.CreateVersion7(receivedAt),
            source.Name,
            DedupKey(source, headers, bodySha256),
            bodySha256,
            receivedAt,
            EnvelopeVersion,
            Type: $"{source.Name}.webhook", // TODO(M3c-03): the provider's event type.
            Subject: null,
            Time: receivedAt,
            DataContentType: MediaType(contentType),
            Extensions: new Dictionary<string, string>(),
            Payload: body);
    }

    private static string DedupKey(Source source, IReadOnlyDictionary<string, string> headers, byte[] bodySha256) =>
        DeliveryIdHeaders.TryGetValue(source.Options.Scheme, out var header)
        && headers.TryGetValue(header, out var id)
        && id.Length is > 0 and <= MaxDedupKeyLength // TODO(M3c-02): dedup keys per scheme replace this.
            ? id
            : "sha256:" + Convert.ToHexStringLower(bodySha256);

    private static string MediaType(string? contentType) =>
        MediaTypeHeaderValue.TryParse(contentType, out var parsed) && parsed.MediaType.Length <= MaxMediaTypeLength
            ? parsed.MediaType.ToString()
            : OctetStream;

    private static string Truncate(string value) =>
        value.Length <= MaxLoggedSourceLength ? value : value[..MaxLoggedSourceLength];
}
