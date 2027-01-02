using System.Text.Json;
using System.Text.Json.Serialization;
using HookR.Core.Delivery;
using HookR.Core.Routing;

namespace HookR.Storage.SqlServer.Entities;

/// <summary>
/// The <c>subscriptions</c> row (card P-05, ADR 0008). The patterns, the filter, and the destination are JSON. A deleted
/// subscription keeps its row, with <see cref="DeletedAt"/> set, because its past deliveries refer to it.
/// </summary>
internal sealed class SubscriptionRow
{
    public Guid Id { get; set; }

    public string TenantId { get; set; } = string.Empty;

    public string Source { get; set; } = string.Empty;

    public string EventTypePatterns { get; set; } = string.Empty;

    public string? AttributeFilter { get; set; }

    public string Destination { get; set; } = string.Empty;

    public string DestinationKey { get; set; } = string.Empty;

    public int MaxAttempts { get; set; }

    public TimeSpan MaxAge { get; set; }

    public bool Paused { get; set; }

    /// <summary>
    /// The names of the subscription's outbound signing secrets, as JSON; never a secret (ADR 0008, decision 6). Null
    /// when there are none.
    /// </summary>
    public string? SigningSecretRefs { get; set; }

    public DateTimeOffset? DeletedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public static SubscriptionRow From(Subscription subscription, string tenantId) => new()
    {
        Id = subscription.Id,
        TenantId = tenantId,
        Source = subscription.Source,
        EventTypePatterns = JsonSerializer.Serialize(subscription.EventTypePatterns),
        AttributeFilter = subscription.AttributeFilter.Count == 0 ? null : JsonSerializer.Serialize(subscription.AttributeFilter),
        Destination = JsonSerializer.Serialize(new StoredDestination(subscription.Destination.Kind, subscription.Destination.Settings)),

        // Each subscription is its own destination until subscriptions share them (ADR 0008, open question 1).
        DestinationKey = DestinationCircuit.KeyFor(subscription.Id),
        MaxAttempts = subscription.MaxAttempts,
        MaxAge = subscription.MaxAge,
        Paused = subscription.Paused,
        SigningSecretRefs = subscription.SigningSecretRefs.Count == 0 ? null : JsonSerializer.Serialize(subscription.SigningSecretRefs),
        CreatedAt = subscription.CreatedAt.ToUniversalTime(),
        UpdatedAt = subscription.UpdatedAt.ToUniversalTime(),
    };

    public Subscription ToSubscription()
    {
        var destination = JsonSerializer.Deserialize<StoredDestination>(Destination)!;
        return new Subscription(
            Id,
            Source,
            JsonSerializer.Deserialize<string[]>(EventTypePatterns)!,
            AttributeFilter is null ? new Dictionary<string, string>() : JsonSerializer.Deserialize<Dictionary<string, string>>(AttributeFilter)!,
            new SubscriptionDestination(destination.Kind, destination.Settings),
            SigningSecretRefs is null ? [] : JsonSerializer.Deserialize<string[]>(SigningSecretRefs)!,
            MaxAttempts,
            MaxAge,
            Paused,
            CreatedAt,
            UpdatedAt);
    }

    /// <summary>The shape of the <c>destination</c> column. Its names are stored, so they never follow a rename in Core.</summary>
    private sealed record StoredDestination(
        [property: JsonPropertyName("kind")] string Kind,
        [property: JsonPropertyName("settings")] JsonElement Settings);
}
