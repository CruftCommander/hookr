namespace HookR.Core.Dedup;

/// <summary>
/// The keys an event is deduplicated on (plan, Request flow, step 3). The store keeps one unique index per key, scoped
/// to the tenant and source, so an event that matches a stored event on either key is a duplicate.
/// </summary>
/// <param name="Primary">The provider's event id, or <c>sha256:</c> and the body hash when the request carries none.</param>
/// <param name="Secondary">
/// <c>sha256:</c> and the body hash, for a scheme whose signature does not cover the event id (GitHub, Shopify);
/// otherwise null. Without it, a captured body resent with a new id header would be stored again.
/// </param>
public sealed record DedupKeys(string Primary, string? Secondary)
{
    /// <summary>The longest key the store holds, in characters.</summary>
    public const int MaxLength = 200;

    /// <summary>The prefix of a body-hash key.</summary>
    public const string BodyHashPrefix = "sha256:";

    /// <summary>Formats a body hash as a key: <c>sha256:</c> and the lowercase hex of the 32-byte SHA-256.</summary>
    /// <param name="bodySha256">The SHA-256 of the raw body.</param>
    /// <exception cref="ArgumentException">The hash is not 32 bytes.</exception>
    public static string BodyHash(ReadOnlySpan<byte> bodySha256)
    {
        if (bodySha256.Length != 32)
        {
            throw new ArgumentException("A SHA-256 hash is 32 bytes.", nameof(bodySha256));
        }

        return BodyHashPrefix + Convert.ToHexStringLower(bodySha256);
    }

    /// <summary>
    /// Whether a provider id can be stored as a key: 1 to <see cref="MaxLength"/> characters with no control characters.
    /// An id that fails falls back to the body hash, so a verified event is never dropped for its id's shape.
    /// </summary>
    /// <param name="id">The provider id, or null when the request carries none.</param>
    public static bool IsUsable(string? id) =>
        id is { Length: > 0 and <= MaxLength } && !id.Any(char.IsControl);
}
