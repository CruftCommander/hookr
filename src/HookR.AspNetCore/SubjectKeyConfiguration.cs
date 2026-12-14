using System.Globalization;
using HookR.Core.Erasure;

namespace HookR.AspNetCore;

/// <summary>Validates and parses <see cref="SubjectKeyOptions"/>. Messages name a key's version, never its value.</summary>
internal static class SubjectKeyConfiguration
{
    public static IEnumerable<string> Validate(SubjectKeyOptions options)
    {
        if (options.Keys.Count == 0)
        {
            yield return "SubjectKeys: a source sets SubjectKeyPaths, so at least one key is required under HookR:SubjectKeys:Keys.";
            yield break;
        }

        var versions = new List<int>();
        foreach (var (name, value) in options.Keys)
        {
            if (!int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var version) || version <= 0)
            {
                yield return $"SubjectKeys: key version '{name}' must be a positive whole number.";
                continue;
            }

            versions.Add(version);
            var bytes = Decode(value);
            if (bytes is null)
            {
                yield return $"SubjectKeys: key version {version} is not valid base64.";
            }
            else if (bytes.Length < SubjectKeyHasher.MinimumKeyBytes)
            {
                yield return $"SubjectKeys: key version {version} is {bytes.Length} bytes; at least {SubjectKeyHasher.MinimumKeyBytes} are required.";
            }
        }

        if (options.CurrentVersion is not { } current || !versions.Contains(current))
        {
            yield return "SubjectKeys: CurrentVersion must name one of the configured key versions.";
        }
    }

    /// <summary>Builds the hasher, or returns null when no keys are configured. Call only after <see cref="Validate"/> passes.</summary>
    public static SubjectKeyHasher? CreateHasher(SubjectKeyOptions options) =>
        options.Keys.Count == 0 || options.CurrentVersion is null
            ? null
            : new SubjectKeyHasher(
                options.Keys.ToDictionary(k => int.Parse(k.Key, CultureInfo.InvariantCulture), k => Decode(k.Value)!),
                options.CurrentVersion.Value);

    private static byte[]? Decode(string value)
    {
        var buffer = new byte[(value.Length * 3 / 4) + 3];
        return Convert.TryFromBase64String(value, buffer, out var written) ? buffer[..written] : null;
    }
}
