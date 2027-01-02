namespace HookR.Core.Routing;

/// <summary>
/// A subscription's event type pattern (ADR 0008, decision 1). It is matched by exact case against the part of an event
/// type after the <c>{source}.</c> prefix: <c>pull_request.opened</c> matches that type only, <c>customer.*</c> matches
/// anything below <c>customer.</c> at any depth, and <c>*</c> matches everything.
/// </summary>
public static class EventTypePattern
{
    private const string Everything = "*";
    private const string BelowSuffix = ".*";

    /// <summary>
    /// Whether <paramref name="pattern"/> can be saved: not empty, with no whitespace or control character, and with a
    /// <c>*</c> only as the whole pattern or as its last part.
    /// </summary>
    /// <param name="pattern">The pattern, or null.</param>
    public static bool IsValid(string? pattern)
    {
        if (string.IsNullOrEmpty(pattern) || pattern.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            return false;
        }

        if (pattern == Everything)
        {
            return true;
        }

        var name = pattern.EndsWith(BelowSuffix, StringComparison.Ordinal) ? pattern[..^BelowSuffix.Length] : pattern;
        return name.Length > 0 && !name.Contains('*', StringComparison.Ordinal);
    }

    /// <summary>Whether the pattern matches. An invalid pattern matches nothing.</summary>
    /// <param name="pattern">The pattern.</param>
    /// <param name="providerType">The event type after its <c>{source}.</c> prefix, for example <c>pull_request.opened</c>.</param>
    public static bool Matches(string pattern, string providerType)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerType);
        if (!IsValid(pattern))
        {
            return false;
        }

        if (pattern == Everything)
        {
            return true;
        }

        if (!pattern.EndsWith(BelowSuffix, StringComparison.Ordinal))
        {
            return string.Equals(pattern, providerType, StringComparison.Ordinal);
        }

        // "customer.*": the type starts with "customer." and has something after it.
        var prefix = pattern.AsSpan(0, pattern.Length - 1);
        return providerType.Length > prefix.Length && providerType.AsSpan().StartsWith(prefix, StringComparison.Ordinal);
    }
}
