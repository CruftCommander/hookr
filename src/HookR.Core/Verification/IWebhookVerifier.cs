namespace HookR.Core.Verification;

/// <summary>
/// Checks that a webhook request was signed by its provider. One implementation per signature scheme.
/// Verification does no I/O, so it is synchronous; the caller loads the secrets and passes them in.
/// See docs/adr/0002-verifier-contract.md.
/// </summary>
public interface IWebhookVerifier
{
    /// <summary>
    /// The scheme this verifier implements: <c>github</c>, <c>shopify</c>, <c>stripe</c>, <c>slack</c>,
    /// <c>standard-webhooks</c>, or <c>generic-hmac</c>. Source configuration names a verifier by this value.
    /// </summary>
    string Scheme { get; }

    /// <summary>
    /// Verifies <paramref name="request"/> against <paramref name="secrets"/>, tried in order. A secret whose
    /// <see cref="SigningSecret.ExpiresAt"/> is at or before now is skipped. When the list is empty or every
    /// secret has expired, the result is <see cref="VerificationFailure.NoUsableSecret"/>.
    /// Never throws for malformed input; a malformed request is a failed result.
    /// </summary>
    /// <param name="request">The raw body and headers exactly as received.</param>
    /// <param name="secrets">The source's signing secrets, newest first during a rotation.</param>
    VerificationResult Verify(WebhookRequest request, IReadOnlyList<SigningSecret> secrets);
}
