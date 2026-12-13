namespace HookR.Core.Verification;

/// <summary>The outcome of <see cref="IWebhookVerifier.Verify"/>.</summary>
/// <param name="IsValid">True when a usable secret produced a matching signature.</param>
/// <param name="Failure">Why verification failed; null when <paramref name="IsValid"/> is true.</param>
/// <param name="MatchedSecretIndex">
/// The index, into the secrets list passed to the verifier, of the secret that matched; null on failure.
/// Feeds the metric that shows which secret is still in use during a rotation.
/// </param>
/// <param name="SignedAt">The provider's signed timestamp, for schemes that sign one; otherwise null.</param>
public sealed record VerificationResult(
    bool IsValid,
    VerificationFailure? Failure,
    int? MatchedSecretIndex,
    DateTimeOffset? SignedAt)
{
    /// <summary>A valid result.</summary>
    /// <param name="matchedSecretIndex">The index of the secret that matched.</param>
    /// <param name="signedAt">The provider's signed timestamp, or null when the scheme signs none.</param>
    public static VerificationResult Valid(int matchedSecretIndex, DateTimeOffset? signedAt = null) =>
        new(true, null, matchedSecretIndex, signedAt);

    /// <summary>A failed result.</summary>
    /// <param name="failure">Why verification failed.</param>
    /// <param name="signedAt">The signed timestamp, when one was parsed before the failure; otherwise null.</param>
    public static VerificationResult Failed(VerificationFailure failure, DateTimeOffset? signedAt = null) =>
        new(false, failure, null, signedAt);
}
