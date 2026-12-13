using System.Text;
using HookR.Core.Verification;
using Microsoft.Extensions.Options;

namespace HookR.Verifiers;

/// <summary>
/// Verifies webhooks from any provider that signs <see cref="GenericHmacOptions.Template"/> with HMAC: the template
/// with <c>{timestamp}</c> replaced by the timestamp header's value, then the raw body bytes. The header holds
/// <see cref="GenericHmacOptions.Prefix"/> followed by the encoded signature. The signature is checked before the
/// timestamp, so a tolerance failure always concerns a timestamp the provider signed.
/// </summary>
public sealed class GenericHmacVerifier : IWebhookVerifier
{
    private readonly TimeProvider _timeProvider;
    private readonly GenericHmacOptions _options;
    private readonly string _templateHead;
    private readonly int _digestLength;

    /// <summary>Creates the verifier.</summary>
    /// <param name="timeProvider">The clock for expiry and the tolerance check.</param>
    /// <param name="options">The scheme's settings. Secrets are not checked here; see <see cref="GenericHmacOptionsValidator.ValidateSecrets"/>.</param>
    /// <exception cref="OptionsValidationException">The settings fail <see cref="GenericHmacOptionsValidator"/>.</exception>
    public GenericHmacVerifier(TimeProvider timeProvider, GenericHmacOptions options)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(options);

        // Checked again here, so a verifier built without the options pipeline can never run on a bad template.
        var validation = new GenericHmacOptionsValidator().Validate(null, options);
        if (validation.Failed)
        {
            throw new OptionsValidationException(Options.DefaultName, typeof(GenericHmacOptions), validation.Failures);
        }

        _timeProvider = timeProvider;
        _options = options;
        _templateHead = options.Template[..^GenericHmacOptionsValidator.BodyPlaceholder.Length];
        _digestLength = HmacSignature.DigestLength(options.Algorithm);
    }

    /// <inheritdoc />
    public string Scheme => "generic-hmac";

    /// <inheritdoc />
    public VerificationResult Verify(WebhookRequest request, IReadOnlyList<SigningSecret> secrets)
    {
        if (!request.Headers.TryGetValue(_options.SignatureHeader, out var header))
        {
            return VerificationResult.Failed(VerificationFailure.MissingSignature);
        }

        var value = header.AsSpan().Trim();
        if (!value.StartsWith(_options.Prefix, StringComparison.Ordinal) || !TryDecode(value[_options.Prefix.Length..], out var signature))
        {
            return VerificationResult.Failed(VerificationFailure.MalformedSignature);
        }

        var prefix = _templateHead;
        DateTimeOffset? signedAt = null;
        if (_options.TimestampHeader is { } timestampHeader)
        {
            if (!request.Headers.TryGetValue(timestampHeader, out var rawTimestamp))
            {
                return VerificationResult.Failed(VerificationFailure.MissingTimestamp);
            }

            var timestamp = rawTimestamp.Trim();
            if (!SignedTimestamp.TryParseUnixSeconds(timestamp, out var parsed))
            {
                return VerificationResult.Failed(VerificationFailure.MalformedTimestamp);
            }

            signedAt = parsed;
            prefix = prefix.Replace(GenericHmacOptionsValidator.TimestampPlaceholder, timestamp, StringComparison.Ordinal);
        }

        var now = _timeProvider.GetUtcNow();
        var result = HmacSignature.MatchSecret(
            secrets, now, _options.Algorithm, Encoding.UTF8.GetBytes(prefix), request.Body.Span, [signature], signedAt);

        // The validator guarantees a timestamp header exactly when ReplayProtection is not None, so a signed time here
        // means the tolerance applies, and its absence means replay protection was turned off on purpose.
        return signedAt is null ? result : SignedTimestamp.ApplyTolerance(result, now, _options.Tolerance);
    }

    private bool TryDecode(ReadOnlySpan<char> text, out byte[] signature) => _options.Encoding == SignatureEncoding.Hex
        ? HmacSignature.TryDecodeHex(text, _digestLength, out signature)
        : HmacSignature.TryDecodeBase64(text, _digestLength, out signature);
}
