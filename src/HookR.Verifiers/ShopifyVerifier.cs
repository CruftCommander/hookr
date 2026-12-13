using HookR.Core.Verification;

namespace HookR.Verifiers;

/// <summary>
/// Verifies Shopify webhooks: header <c>X-Shopify-Hmac-Sha256</c>, value the base64 HMAC-SHA256 of the raw body.
/// Shopify signs no timestamp.
/// </summary>
/// <param name="timeProvider">The clock used to skip expired secrets.</param>
public sealed class ShopifyVerifier(TimeProvider timeProvider) : IWebhookVerifier
{
    private const string SignatureHeader = "X-Shopify-Hmac-Sha256";

    /// <inheritdoc />
    public string Scheme => "shopify";

    /// <inheritdoc />
    public VerificationResult Verify(WebhookRequest request, IReadOnlyList<SigningSecret> secrets)
    {
        if (!request.Headers.TryGetValue(SignatureHeader, out var header))
        {
            return VerificationResult.Failed(VerificationFailure.MissingSignature);
        }

        if (!HmacSignature.TryDecodeBase64(header.AsSpan().Trim(), HmacSignature.DigestLength(HmacAlgorithm.Sha256), out var signature))
        {
            return VerificationResult.Failed(VerificationFailure.MalformedSignature);
        }

        return HmacSignature.MatchSecret(
            secrets, timeProvider.GetUtcNow(), HmacAlgorithm.Sha256, [], request.Body.Span, [signature]);
    }
}
