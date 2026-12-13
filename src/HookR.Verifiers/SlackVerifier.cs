using System.Globalization;
using System.Text;
using HookR.Core.Verification;

namespace HookR.Verifiers;

/// <summary>
/// Verifies Slack requests. Header <c>X-Slack-Request-Timestamp</c> is the Unix timestamp, and
/// <c>X-Slack-Signature</c> is <c>v0=</c> plus the hex HMAC-SHA256 of <c>v0:{timestamp}:{body}</c>.
/// The signature is checked before the timestamp, so a tolerance failure always concerns a timestamp Slack signed.
/// Answering Slack's <c>url_verification</c> challenge is the ingest route's job, after verification.
/// </summary>
public sealed class SlackVerifier : IWebhookVerifier
{
    private const string TimestampHeader = "X-Slack-Request-Timestamp";
    private const string SignatureHeader = "X-Slack-Signature";
    private const string Prefix = "v0=";

    private static readonly long MaxUnixSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _tolerance;

    /// <summary>Creates the verifier.</summary>
    /// <param name="timeProvider">The clock for expiry and the tolerance check.</param>
    /// <param name="options">The tolerance setting.</param>
    /// <exception cref="ArgumentOutOfRangeException">The tolerance is zero or negative.</exception>
    public SlackVerifier(TimeProvider timeProvider, SlackVerifierOptions options)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Tolerance, TimeSpan.Zero, nameof(options));

        _timeProvider = timeProvider;
        _tolerance = options.Tolerance;
    }

    /// <inheritdoc />
    public string Scheme => "slack";

    /// <inheritdoc />
    public VerificationResult Verify(WebhookRequest request, IReadOnlyList<SigningSecret> secrets)
    {
        if (!request.Headers.TryGetValue(SignatureHeader, out var header))
        {
            return VerificationResult.Failed(VerificationFailure.MissingSignature);
        }

        var value = header.AsSpan().Trim();
        if (!value.StartsWith(Prefix, StringComparison.Ordinal)
            || !HmacSignature.TryDecodeHex(value[Prefix.Length..], HmacSignature.DigestLength(HmacAlgorithm.Sha256), out var signature))
        {
            return VerificationResult.Failed(VerificationFailure.MalformedSignature);
        }

        if (!request.Headers.TryGetValue(TimestampHeader, out var rawTimestamp))
        {
            return VerificationResult.Failed(VerificationFailure.MissingTimestamp);
        }

        var timestamp = rawTimestamp.Trim();
        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var unixSeconds)
            || unixSeconds > MaxUnixSeconds)
        {
            return VerificationResult.Failed(VerificationFailure.MalformedTimestamp);
        }

        var signedAt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
        var now = _timeProvider.GetUtcNow();
        var prefix = Encoding.ASCII.GetBytes($"v0:{timestamp}:");
        var result = HmacSignature.MatchSecret(
            secrets, now, HmacAlgorithm.Sha256, prefix, request.Body.Span, [signature], signedAt);
        if (!result.IsValid)
        {
            return result;
        }

        return (now - signedAt).Duration() > _tolerance
            ? VerificationResult.Failed(VerificationFailure.TimestampOutsideTolerance, signedAt)
            : result;
    }
}
