using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using HookR.Core.Delivery;

namespace HookR.Sinks.Http;

/// <summary>
/// Posts an event to a URL as a CloudEvents JSON envelope, signed under the Standard Webhooks specification (card P-11).
/// Any <c>2xx</c> is a success; everything else is a failed attempt. It is internal, so nothing outside this project can
/// use it before the address check of card P-12 exists.
/// </summary>
internal sealed class HttpSink(IOutboundSecretProvider secrets, TimeProvider timeProvider, HttpMessageHandler handler) : IDestinationSink, IDisposable
{
    /// <summary>The code recorded when no connection was made, or it broke before a response.</summary>
    public const string ConnectFailedErrorCode = "connect_failed";

    /// <summary>The code recorded when the TLS handshake failed, for example for a certificate that is not trusted.</summary>
    public const string TlsFailedErrorCode = "tls_failed";

    private static readonly MediaTypeHeaderValue CloudEventsJson = new("application/cloudevents+json");

    // Not an HttpClient: its own timeout would compete with the dispatcher's, and it reads the body by default.
    private readonly HttpMessageInvoker _http = new(handler, disposeHandler: true);

    /// <inheritdoc />
    public string Kind => HttpDestination.Kind;

    /// <summary>
    /// The connection settings every request uses: no redirect, cookie, or system proxy, and no part of a response body is
    /// read, not even to keep the connection open.
    /// </summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        MaxResponseDrainSize = 0,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2), // so a changed DNS answer is picked up
    };

    /// <inheritdoc />
    public async Task<DeliveryAttemptResult> SendAsync(DestinationMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (HttpDestination.Read(message.Destination.Settings, out var url) is not null)
        {
            // The validator refuses such settings, so only a row written another way gets here.
            return DeliveryAttemptResult.Failure(Dispatcher.SinkErrorCode);
        }

        // Null also when the subscription names no secret: HookR sends nothing unsigned.
        if (await secrets.ResolveAsync(message.SigningSecretRefs, cancellationToken).ConfigureAwait(false) is not { Count: > 0 } keys)
        {
            return DeliveryAttemptResult.Failure(IOutboundSecretProvider.UnavailableErrorCode);
        }

        using var request = Sign(url!, message, keys);
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return DeliveryAttemptResult.Success;
            }

            var status = (int)response.StatusCode;
            var retryAfter = response.Headers.TryGetValues("Retry-After", out var values) ? values.First() : null;
            return DeliveryAttemptResult.Failure(
                string.Create(CultureInfo.InvariantCulture, $"http_{status}"),
                RetrySchedule.ParseRetryAfter(status, retryAfter, timeProvider.GetUtcNow()));
        }
        catch (HttpRequestException exception)
        {
            return DeliveryAttemptResult.Failure(
                exception.HttpRequestError == HttpRequestError.SecureConnectionError ? TlsFailedErrorCode : ConnectFailedErrorCode);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _http.Dispose();

    // Signed content: {webhook-id}.{webhook-timestamp}.{body}, with one v1 signature for each key.
    private HttpRequestMessage Sign(Uri url, DestinationMessage message, IReadOnlyList<ReadOnlyMemory<byte>> keys)
    {
        var body = message.Envelope.ToJson();
        var timestamp = timeProvider.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var signed = (byte[])[.. Encoding.UTF8.GetBytes($"{message.IdempotencyKey}.{timestamp}."), .. body];

        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = CloudEventsJson;
        request.Headers.Add("webhook-id", message.IdempotencyKey);
        request.Headers.Add("webhook-timestamp", timestamp);
        request.Headers.Add("webhook-signature", string.Join(' ', keys.Select(key => "v1," + Convert.ToBase64String(HMACSHA256.HashData(key.Span, signed)))));
        return request;
    }
}
