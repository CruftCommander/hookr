using HookR.Core.Dedup;

namespace HookR.Core.Envelope;

/// <summary>
/// Builds the envelope for an accepted request (plan, Canonical envelope): <c>type</c> is
/// <c>{source}.{provider event type}</c>, <c>time</c> is the provider's event time or the receive time, and the
/// extensions carry the trace context and the provider's resource version when there is one.
/// </summary>
public static class EnvelopeFactory
{
    /// <summary>The provider event type used when the request names none, or names one HookR cannot store.</summary>
    public const string UnknownProviderType = "webhook";

    /// <summary>The longest <c>type</c>, in characters: the <c>ce_type</c> column.</summary>
    public const int MaxTypeLength = 200;

    /// <summary>The longest extension value HookR keeps, in characters.</summary>
    public const int MaxExtensionValueLength = 200;

    /// <summary>Creates the envelope.</summary>
    /// <param name="id">HookR's id for the event.</param>
    /// <param name="sourceName">The configured source name.</param>
    /// <param name="metadata">What the provider says about the event.</param>
    /// <param name="receivedAt">When HookR accepted the request.</param>
    /// <param name="dataContentType">The request's media type.</param>
    /// <param name="traceParent">The W3C <c>traceparent</c> of the ingest request, or null.</param>
    /// <param name="resourceVersion">The provider's resource version or updated-at, or null.</param>
    /// <param name="payload">The raw body.</param>
    public static CloudEventEnvelope Create(
        Guid id,
        string sourceName,
        EventMetadata metadata,
        DateTimeOffset receivedAt,
        string dataContentType,
        string? traceParent,
        string? resourceVersion,
        ReadOnlyMemory<byte> payload)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceName);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentException.ThrowIfNullOrEmpty(dataContentType);

        var extensions = new Dictionary<string, string>(StringComparer.Ordinal);
        if (IsStorable(traceParent, MaxExtensionValueLength))
        {
            extensions[CloudEventEnvelope.TraceParentExtension] = traceParent!;
        }

        if (IsStorable(resourceVersion, MaxExtensionValueLength))
        {
            extensions[CloudEventEnvelope.ResourceVersionExtension] = resourceVersion!;
        }

        return new CloudEventEnvelope(
            id,
            sourceName,
            EventType(sourceName, metadata.ProviderType),
            metadata.ProviderTime ?? receivedAt,
            dataContentType,
            Subject: null,
            extensions,
            payload);
    }

    /// <summary>
    /// <c>{source}.{provider type}</c>, or <c>{source}.webhook</c> when the provider type is missing, holds a control
    /// character or whitespace, or would make the type longer than <see cref="MaxTypeLength"/>.
    /// </summary>
    /// <param name="sourceName">The configured source name.</param>
    /// <param name="providerType">The provider's event type, or null.</param>
    public static string EventType(string sourceName, string? providerType)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceName);
        var usable = IsStorable(providerType, MaxTypeLength - sourceName.Length - 1) && !providerType!.Any(char.IsWhiteSpace);
        return $"{sourceName}.{(usable ? providerType : UnknownProviderType)}";
    }

    private static bool IsStorable(string? value, int maxLength) =>
        value is { Length: > 0 } && value.Length <= maxLength && DedupKeys.IsUsable(value);
}
