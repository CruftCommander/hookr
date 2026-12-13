using HookR.Core.Verification;

namespace HookR.Verifiers;

/// <summary>
/// Verifies GitHub webhooks: header <c>X-Hub-Signature-256</c>, value <c>sha256=</c> plus the hex HMAC-SHA256
/// of the raw body. GitHub signs no timestamp. The legacy SHA-1 header <c>X-Hub-Signature</c> is not accepted.
/// </summary>
/// <param name="timeProvider">The clock used to skip expired secrets.</param>
public sealed class GitHubVerifier(TimeProvider timeProvider) : IWebhookVerifier
{
    private const string SignatureHeader = "X-Hub-Signature-256";
    private const string Prefix = "sha256=";

    /// <inheritdoc />
    public string Scheme => "github";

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

        var now = timeProvider.GetUtcNow();
        var anyUsable = false;
        for (var i = 0; i < secrets.Count; i++)
        {
            if (!secrets[i].IsUsableAt(now))
            {
                continue;
            }

            anyUsable = true;
            var expected = HmacSignature.Compute(HmacAlgorithm.Sha256, secrets[i].Key.Span, request.Body.Span);
            if (HmacSignature.FixedTimeEquals(expected, signature))
            {
                return VerificationResult.Valid(i);
            }
        }

        return VerificationResult.Failed(anyUsable ? VerificationFailure.SignatureMismatch : VerificationFailure.NoUsableSecret);
    }
}
