using System.Globalization;
using System.Text;
using HookR.Core.Verification;

namespace HookR.Verifiers;

/// <summary>
/// Verifies Stripe webhooks. Header <c>Stripe-Signature</c> is a comma-separated list of <c>key=value</c> pairs:
/// <c>t</c> is the Unix timestamp, and each <c>v1</c> is the lowercase hex HMAC-SHA256 of <c>{t}.{body}</c>.
/// There may be several <c>v1</c> entries (Stripe sends one per active secret during a rotation); the request is
/// valid when any of them matches any usable secret. <c>v0</c> and unknown keys are ignored.
/// The signature is checked before the timestamp, as Stripe's libraries do, so a tolerance failure always concerns
/// a timestamp Stripe really signed.
/// </summary>
public sealed class StripeVerifier : IWebhookVerifier
{
    private const string SignatureHeader = "Stripe-Signature";

    private static readonly long MaxUnixSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _tolerance;

    /// <summary>Creates the verifier.</summary>
    /// <param name="timeProvider">The clock for expiry and the tolerance check.</param>
    /// <param name="options">The tolerance setting.</param>
    /// <exception cref="ArgumentOutOfRangeException">The tolerance is zero or negative.</exception>
    public StripeVerifier(TimeProvider timeProvider, StripeVerifierOptions options)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.Tolerance, TimeSpan.Zero, nameof(options));

        _timeProvider = timeProvider;
        _tolerance = options.Tolerance;
    }

    /// <inheritdoc />
    public string Scheme => "stripe";

    /// <inheritdoc />
    public VerificationResult Verify(WebhookRequest request, IReadOnlyList<SigningSecret> secrets)
    {
        if (!request.Headers.TryGetValue(SignatureHeader, out var header))
        {
            return VerificationResult.Failed(VerificationFailure.MissingSignature);
        }

        string? timestamp = null;
        var candidates = new List<string>();
        foreach (var part in header.Split(','))
        {
            var separator = part.IndexOf('=', StringComparison.Ordinal);
            if (separator < 0)
            {
                continue;
            }

            var key = part[..separator].Trim();
            var value = part[(separator + 1)..].Trim();
            if (key == "t")
            {
                timestamp = value;
            }
            else if (key == "v1")
            {
                candidates.Add(value);
            }
        }

        if (timestamp is null)
        {
            return VerificationResult.Failed(VerificationFailure.MissingTimestamp);
        }

        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var unixSeconds)
            || unixSeconds > MaxUnixSeconds)
        {
            return VerificationResult.Failed(VerificationFailure.MalformedTimestamp);
        }

        if (candidates.Count == 0)
        {
            return VerificationResult.Failed(VerificationFailure.MissingSignature);
        }

        var digestLength = HmacSignature.DigestLength(HmacAlgorithm.Sha256);
        var signatures = new List<byte[]>(candidates.Count);
        foreach (var candidate in candidates)
        {
            if (HmacSignature.TryDecodeHex(candidate, digestLength, out var signature))
            {
                signatures.Add(signature);
            }
        }

        if (signatures.Count == 0)
        {
            return VerificationResult.Failed(VerificationFailure.MalformedSignature);
        }

        var signedAt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
        var now = _timeProvider.GetUtcNow();
        var prefix = Encoding.ASCII.GetBytes(timestamp + ".");
        var result = HmacSignature.MatchSecret(
            secrets, now, HmacAlgorithm.Sha256, prefix, request.Body.Span, signatures, signedAt);
        if (!result.IsValid)
        {
            return result;
        }

        return (now - signedAt).Duration() > _tolerance
            ? VerificationResult.Failed(VerificationFailure.TimestampOutsideTolerance, signedAt)
            : result;
    }
}
