using System.Security.Cryptography;
using System.Text;

namespace HookR.Core.Erasure;

/// <summary>
/// Turns subject key values into <see cref="SubjectKey"/> HMACs with the current key version. The keys come from
/// configuration in v0.1.0; M7 moves them to a secret store. The value is hashed exactly as the provider sent it, so an
/// erasure request must name the same value.
/// </summary>
public sealed class SubjectKeyHasher
{
    /// <summary>The fewest bytes an HMAC key may have: 32, the SHA-256 output size.</summary>
    public const int MinimumKeyBytes = 32;

    private readonly byte[] _currentKey;

    /// <summary>Creates the hasher.</summary>
    /// <param name="keys">Every configured key, by version.</param>
    /// <param name="currentVersion">The version new rows are written with; it must be in <paramref name="keys"/>.</param>
    /// <exception cref="ArgumentException">The current version is missing, or a key is shorter than <see cref="MinimumKeyBytes"/>.</exception>
    public SubjectKeyHasher(IReadOnlyDictionary<int, byte[]> keys, int currentVersion)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (!keys.TryGetValue(currentVersion, out var current))
        {
            throw new ArgumentException($"No subject key has version {currentVersion}.", nameof(currentVersion));
        }

        var shortVersions = keys.Where(k => k.Value.Length < MinimumKeyBytes).Select(k => k.Key).Order().ToList();
        if (shortVersions.Count > 0)
        {
            throw new ArgumentException($"Subject key versions {string.Join(", ", shortVersions)} are shorter than {MinimumKeyBytes} bytes.", nameof(keys));
        }

        _currentKey = [.. current];
        CurrentVersion = currentVersion;
    }

    /// <summary>The key version new rows are written with.</summary>
    public int CurrentVersion { get; }

    /// <summary>Hashes each distinct value once with the current key.</summary>
    /// <param name="values">The subject key values found in the event.</param>
    public IReadOnlyList<SubjectKey> Hash(IEnumerable<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return [.. values.Distinct(StringComparer.Ordinal).Select(v => new SubjectKey(HMACSHA256.HashData(_currentKey, Encoding.UTF8.GetBytes(v)), CurrentVersion))];
    }
}
