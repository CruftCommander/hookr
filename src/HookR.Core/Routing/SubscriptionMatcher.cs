namespace HookR.Core.Routing;

/// <summary>
/// Decides which subscriptions want an event (ADR 0008, decisions 1 to 3). It sees the event's attributes and never its
/// payload, so a later backfill can use it without loading payloads.
/// </summary>
public static class SubscriptionMatcher
{
    /// <summary>The filter name for the event's media type. Every other name is a CloudEvents extension.</summary>
    public const string DataContentTypeAttribute = "datacontenttype";

    /// <summary>
    /// Returns the ids of the matching subscriptions, in the order given. One matches when its source is the event's, at
    /// least one pattern matches the type, and every filter entry equals the event's attribute. A paused subscription
    /// matches too: its deliveries wait until it is resumed.
    /// </summary>
    /// <param name="subscriptions">The subscriptions to check.</param>
    /// <param name="source">The event's configured source name, for example <c>github</c>.</param>
    /// <param name="type">The CloudEvents <c>type</c>, for example <c>github.pull_request.opened</c>.</param>
    /// <param name="dataContentType">The CloudEvents <c>datacontenttype</c>.</param>
    /// <param name="extensions">The CloudEvents extension attributes.</param>
    public static IReadOnlyList<Guid> Match(
        IEnumerable<Subscription> subscriptions,
        string source,
        string type,
        string dataContentType,
        IReadOnlyDictionary<string, string> extensions)
    {
        ArgumentNullException.ThrowIfNull(subscriptions);
        ArgumentException.ThrowIfNullOrEmpty(source);
        ArgumentException.ThrowIfNullOrEmpty(type);
        ArgumentNullException.ThrowIfNull(dataContentType);
        ArgumentNullException.ThrowIfNull(extensions);

        var prefix = source + ".";
        if (type.Length == prefix.Length || !type.StartsWith(prefix, StringComparison.Ordinal))
        {
            return [];
        }

        var providerType = type[prefix.Length..];
        return [.. subscriptions
            .Where(subscription =>
                string.Equals(subscription.Source, source, StringComparison.Ordinal)
                && subscription.EventTypePatterns.Any(pattern => EventTypePattern.Matches(pattern, providerType))
                && subscription.AttributeFilter.All(entry => HasValue(entry.Key, entry.Value, dataContentType, extensions)))
            .Select(subscription => subscription.Id)];
    }

    private static bool HasValue(string name, string expected, string dataContentType, IReadOnlyDictionary<string, string> extensions)
    {
        var actual = name == DataContentTypeAttribute ? dataContentType : extensions.GetValueOrDefault(name);
        return string.Equals(actual, expected, StringComparison.Ordinal);
    }
}
