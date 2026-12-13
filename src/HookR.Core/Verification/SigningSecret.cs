namespace HookR.Core.Verification;

/// <summary>
/// One signing secret for a source. A source holds an ordered list so a secret can be rotated without
/// rejecting webhooks signed with the old one: add the new secret, then expire the old one.
/// </summary>
/// <param name="Key">The raw key bytes, already decoded from whatever form the provider issues.</param>
/// <param name="ExpiresAt">When the secret stops being accepted; null for no expiry.</param>
public sealed record SigningSecret(ReadOnlyMemory<byte> Key, DateTimeOffset? ExpiresAt)
{
    /// <summary>
    /// True when the secret may be used at <paramref name="now"/>: it has no expiry, or its expiry is after now.
    /// A secret that expires exactly at <paramref name="now"/> is not usable.
    /// </summary>
    /// <param name="now">The current time, from the injected <see cref="TimeProvider"/>.</param>
    public bool IsUsableAt(DateTimeOffset now) => ExpiresAt is null || ExpiresAt.Value > now;
}
