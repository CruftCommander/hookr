using System.Globalization;
using HookR.Core.Dedup;
using HookR.Core.Verification;

namespace HookR.Core.Envelope;

/// <summary>
/// GitHub: the <c>X-GitHub-Event</c> header, plus the body's top-level <c>action</c> when it has one, so a pull request
/// opening is <c>pull_request.opened</c>. GitHub sends no event time.
/// </summary>
public sealed class GitHubEventMetadataReader : IEventMetadataReader
{
    private static readonly JsonFieldPath Action = EventFields.Path("$.action");

    /// <inheritdoc />
    public EventMetadata Read(WebhookRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Headers.TryGetValue("X-GitHub-Event", out var name) || string.IsNullOrWhiteSpace(name))
        {
            return EventMetadata.Empty;
        }

        var action = Action.ReadScalar(request.Body);
        return new EventMetadata(string.IsNullOrWhiteSpace(action) ? name : $"{name}.{action}", null);
    }
}

/// <summary>
/// Shopify: the <c>X-Shopify-Topic</c> header with <c>/</c> written as <c>.</c> (<c>orders/create</c> becomes
/// <c>orders.create</c>), and the <c>X-Shopify-Triggered-At</c> header as the event time.
/// </summary>
public sealed class ShopifyEventMetadataReader : IEventMetadataReader
{
    /// <inheritdoc />
    public EventMetadata Read(WebhookRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Headers.TryGetValue("X-Shopify-Topic", out var topic);
        request.Headers.TryGetValue("X-Shopify-Triggered-At", out var triggeredAt);
        return new EventMetadata(topic?.Replace('/', '.'), EventFields.IsoTime(triggeredAt));
    }
}

/// <summary>Stripe: the event's top-level <c>type</c>, and <c>created</c> (Unix seconds) as the event time.</summary>
public sealed class StripeEventMetadataReader : IEventMetadataReader
{
    private static readonly JsonFieldPath Type = EventFields.Path("$.type");
    private static readonly JsonFieldPath Created = EventFields.Path("$.created");

    /// <inheritdoc />
    public EventMetadata Read(WebhookRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new EventMetadata(Type.ReadScalar(request.Body), EventFields.UnixTime(Created.ReadScalar(request.Body)));
    }
}

/// <summary>
/// Slack: the inner <c>event.type</c> of an Events API callback, otherwise the top-level <c>type</c>; and
/// <c>event_time</c> (Unix seconds) as the event time. Slash commands and interactivity are form-encoded and name
/// neither.
/// </summary>
public sealed class SlackEventMetadataReader : IEventMetadataReader
{
    private static readonly JsonFieldPath InnerType = EventFields.Path("$.event.type");
    private static readonly JsonFieldPath Type = EventFields.Path("$.type");
    private static readonly JsonFieldPath EventTime = EventFields.Path("$.event_time");

    /// <inheritdoc />
    public EventMetadata Read(WebhookRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var type = InnerType.ReadScalar(request.Body) ?? Type.ReadScalar(request.Body);
        return new EventMetadata(type, EventFields.UnixTime(EventTime.ReadScalar(request.Body)));
    }
}

/// <summary>
/// Standard Webhooks: the payload's top-level <c>type</c>, and its <c>timestamp</c> (ISO 8601) as the event time.
/// </summary>
public sealed class StandardWebhooksEventMetadataReader : IEventMetadataReader
{
    private static readonly JsonFieldPath Type = EventFields.Path("$.type");
    private static readonly JsonFieldPath Timestamp = EventFields.Path("$.timestamp");

    /// <inheritdoc />
    public EventMetadata Read(WebhookRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new EventMetadata(Type.ReadScalar(request.Body), EventFields.IsoTime(Timestamp.ReadScalar(request.Body)));
    }
}

/// <summary>
/// Generic HMAC: the event type from a configured header or JSON field, or none. Generic sources name no event time.
/// </summary>
public sealed class GenericHmacEventMetadataReader : IEventMetadataReader
{
    private readonly string? _typeHeader;
    private readonly JsonFieldPath? _typePath;

    /// <summary>Creates the reader. At most one of <paramref name="typeHeader"/> and <paramref name="typePath"/> may be set.</summary>
    /// <param name="typeHeader">The header that carries the event type, or null.</param>
    /// <param name="typePath">The body field that carries the event type, or null.</param>
    public GenericHmacEventMetadataReader(string? typeHeader, JsonFieldPath? typePath)
    {
        if (typeHeader is not null && typePath is not null)
        {
            throw new ArgumentException("Configure an event type header or an event type JSON path, not both.", nameof(typePath));
        }

        _typeHeader = typeHeader;
        _typePath = typePath;
    }

    /// <inheritdoc />
    public EventMetadata Read(WebhookRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        string? type = null;
        if (_typeHeader is not null)
        {
            request.Headers.TryGetValue(_typeHeader, out type);
        }
        else if (_typePath is not null)
        {
            type = _typePath.ReadScalar(request.Body);
        }

        return new EventMetadata(type, null);
    }
}

/// <summary>Parsing shared by the readers.</summary>
internal static class EventFields
{
    public static JsonFieldPath Path(string text) => JsonFieldPath.Parse(text);

    public static DateTimeOffset? UnixTime(string? seconds) =>
        long.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
        && value <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? DateTimeOffset.FromUnixTimeSeconds(value)
            : null;

    public static DateTimeOffset? IsoTime(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)
            ? value.ToUniversalTime()
            : null;
}
