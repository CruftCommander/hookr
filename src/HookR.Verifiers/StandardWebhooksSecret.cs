namespace HookR.Verifiers;

/// <summary>
/// Reads a Standard Webhooks signing secret, which providers issue as <c>whsec_</c> followed by the base64 key.
/// </summary>
public static class StandardWebhooksSecret
{
    private const string Prefix = "whsec_";

    /// <summary>
    /// Returns the key bytes of a <c>whsec_&lt;base64&gt;</c> secret. The message of any exception never contains
    /// the value, so a misconfigured secret cannot leak into a log.
    /// </summary>
    /// <param name="value">The secret as the provider issued it.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is null.</exception>
    /// <exception cref="FormatException">The value does not start with <c>whsec_</c>, or the rest is not non-empty base64.</exception>
    public static byte[] Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!value.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new FormatException("A Standard Webhooks secret must start with whsec_.");
        }

        var encoded = value.AsSpan(Prefix.Length);
        var buffer = new byte[encoded.Length / 4 * 3];
        if (encoded.IsEmpty || !Convert.TryFromBase64Chars(encoded, buffer, out var written))
        {
            throw new FormatException("A Standard Webhooks secret must be whsec_ followed by non-empty base64.");
        }

        return buffer[..written];
    }
}
