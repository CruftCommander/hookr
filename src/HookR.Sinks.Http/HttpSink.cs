using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HookR.Core.Delivery;

namespace HookR.Sinks.Http;

/// <summary>
/// Posts an event to a URL as a CloudEvents JSON envelope, signed under the Standard Webhooks specification (card P-11).
/// Any <c>2xx</c> is a success; everything else is a failed attempt. It makes its own connections through
/// <see cref="DestinationConnector"/>, so there is no way to build one without the address check of card P-12.
/// </summary>
internal sealed class HttpSink(IOutboundSecretProvider secrets, TimeProvider timeProvider, DestinationConnector connector, ServerTrust trust)
    : IDestinationSink, IDisposable
{
    /// <summary>The code recorded when no connection was made, or it broke before a response.</summary>
    public const string ConnectFailedErrorCode = "connect_failed";

    /// <summary>The code recorded when the TLS handshake failed, for example for a certificate that is not trusted.</summary>
    public const string TlsFailedErrorCode = "tls_failed";

    /// <summary>The code recorded when the destination resolves to an address HookR may not connect to.</summary>
    public const string BlockedAddressErrorCode = "blocked_address";

    private static readonly MediaTypeHeaderValue CloudEventsJson = new("application/cloudevents+json");

    // Not an HttpClient: its own timeout would compete with the dispatcher's, and it reads the body by default.
    private readonly HttpMessageInvoker _http = new(CreateHandler(connector, trust), disposeHandler: true);

    /// <inheritdoc />
    public string Kind => HttpDestination.Kind;

    /// <summary>
    /// The connection settings every request uses: no redirect, cookie, or system proxy, and no part of a response body is
    /// read, not even to keep the connection open. Nothing connects except through <paramref name="connector"/>: a proxy or
    /// a redirect would be a way around it.
    /// </summary>
    /// <param name="connector">Opens every connection, after the address check.</param>
    /// <param name="trust">Which server certificates are accepted.</param>
    internal static SocketsHttpHandler CreateHandler(DestinationConnector connector, ServerTrust trust) => new()
    {
        ConnectCallback = connector.ConnectAsync,
        SslOptions = { CertificateChainPolicy = trust.ChainPolicy },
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
                exception.InnerException is BlockedAddressException ? BlockedAddressErrorCode
                : exception.HttpRequestError == HttpRequestError.SecureConnectionError ? TlsFailedErrorCode
                : ConnectFailedErrorCode);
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

        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new ByteArrayContent(body),

            // Exactly 1.1: HTTP/3 runs over QUIC, which would not go through the connection hook.
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Content.Headers.ContentType = CloudEventsJson;
        request.Headers.Add("webhook-id", message.IdempotencyKey);
        request.Headers.Add("webhook-timestamp", timestamp);
        request.Headers.Add("webhook-signature", string.Join(' ', keys.Select(key => "v1," + Convert.ToBase64String(HMACSHA256.HashData(key.Span, signed)))));
        return request;
    }
}

/// <summary>
/// Which server certificates the sink accepts: the operating system's trust, unless a test sets its own. Internal, so no
/// setting can loosen it.
/// </summary>
internal sealed class ServerTrust
{
    public X509ChainPolicy? ChainPolicy { get; init; }
}
