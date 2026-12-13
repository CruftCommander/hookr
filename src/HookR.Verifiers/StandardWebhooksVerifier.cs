using System.Text;
using HookR.Core.Verification;

namespace HookR.Verifiers;

/// <summary>
/// Verifies webhooks signed under the Standard Webhooks specification. Headers <c>webhook-id</c>,
/// <c>webhook-timestamp</c>, and <c>webhook-signature</c>; the signed content is
/// <c>{webhook-id}.{webhook-timestamp}.{body}</c>; the signature header is a space-delimited list of
/// <c>version,base64</c> entries, of which only <c>v1</c> (HMAC-SHA256) counts. <c>v1a</c>, <c>v2a</c>, and unknown
/// versions are ignored. The body is signed as raw bytes and never decoded as text.
/// </summary>
public sealed class StandardWebhooksVerifier : IWebhookVerifier
{
    private const string IdHeader = "webhook-id";
    private const string TimestampHeader = "webhook-timestamp";
    private const string SignatureHeader = "webhook-signature";

    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _tolerance;

    /// <summary>Creates the verifier.</summary>
    /// <param name="timeProvider">The clock for expiry and the tolerance check.</param>
    /// <param name="options">The tolerance setting.</param>
    /// <exception cref="ArgumentOutOfRangeException">The tolerance is zero or negative.</exception>
    public StandardWebhooksVerifier(TimeProvider timeProvider, StandardWebhooksVerifierOptions options)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(options);
        SignedTimestamp.ThrowIfNotPositive(options.Tolerance, nameof(options));

        _timeProvider = timeProvider;
        _tolerance = options.Tolerance;
    }

    /// <inheritdoc />
    public string Scheme => "standard-webhooks";

    /// <inheritdoc />
    public VerificationResult Verify(WebhookRequest request, IReadOnlyList<SigningSecret> secrets)
    {
        // The id is part of the signed content, so without it there is nothing to verify.
        if (!request.Headers.TryGetValue(SignatureHeader, out var header)
            || !request.Headers.TryGetValue(IdHeader, out var id))
        {
            return VerificationResult.Failed(VerificationFailure.MissingSignature);
        }

        if (!request.Headers.TryGetValue(TimestampHeader, out var rawTimestamp))
        {
            return VerificationResult.Failed(VerificationFailure.MissingTimestamp);
        }

        var timestamp = rawTimestamp.Trim();
        if (!SignedTimestamp.TryParseUnixSeconds(timestamp, out var signedAt))
        {
            return VerificationResult.Failed(VerificationFailure.MalformedTimestamp);
        }

        var digestLength = HmacSignature.DigestLength(HmacAlgorithm.Sha256);
        var foundV1 = false;
        var signatures = new List<byte[]>();
        foreach (var entry in header.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var comma = entry.IndexOf(',', StringComparison.Ordinal);
            if (comma < 0 || entry[..comma] != "v1")
            {
                continue;
            }

            foundV1 = true;
            if (HmacSignature.TryDecodeBase64(entry.AsSpan(comma + 1), digestLength, out var signature))
            {
                signatures.Add(signature);
            }
        }

        if (!foundV1)
        {
            return VerificationResult.Failed(VerificationFailure.MissingSignature);
        }

        if (signatures.Count == 0)
        {
            return VerificationResult.Failed(VerificationFailure.MalformedSignature);
        }

        var now = _timeProvider.GetUtcNow();
        var prefix = Encoding.UTF8.GetBytes($"{id}.{timestamp}.");
        var result = HmacSignature.MatchSecret(
            secrets, now, HmacAlgorithm.Sha256, prefix, request.Body.Span, signatures, signedAt);
        return SignedTimestamp.ApplyTolerance(result, now, _tolerance);
    }
}
