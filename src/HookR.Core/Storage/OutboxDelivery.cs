using HookR.Core.Delivery;

namespace HookR.Core.Storage;

/// <summary>
/// One delivery of one event to one subscription, as stored in <c>outbox_deliveries</c>. The destination is not
/// here: the claim reads it from the subscription, so a destination change takes effect on the next attempt.
/// </summary>
/// <param name="Id">The delivery's id, a version 7 GUID.</param>
/// <param name="InboxEventId">The event being delivered.</param>
/// <param name="SubscriptionId">The subscription that matched it.</param>
/// <param name="State">Where the delivery stands.</param>
/// <param name="AttemptCount">Attempts made so far; every claim makes exactly one.</param>
/// <param name="NextAttemptAt">The earliest time a dispatcher may claim it, on the database clock.</param>
/// <param name="LeaseExpiresAt">When the current lease ends, on the database clock; null unless leased.</param>
/// <param name="ClaimToken">The current claim's fencing token; null unless leased. Completing a delivery must present it.</param>
/// <param name="IdempotencyKey">Sent with every attempt. A redeliver-mode replay reuses it; a rebuild-mode replay derives a new one.</param>
/// <param name="ReplayId">The replay that created this row; null for a delivery made at ingest.</param>
/// <param name="CreatedAt">When the row was written, on the database clock; the subscription's maximum age counts from here until the row is requeued.</param>
/// <param name="LastErrorCode">A short code for the last failure, such as <c>http_503</c> or <c>timeout</c>; never a response body.</param>
public sealed record OutboxDelivery(
    Guid Id,
    Guid InboxEventId,
    Guid SubscriptionId,
    DeliveryState State,
    int AttemptCount,
    DateTimeOffset NextAttemptAt,
    DateTimeOffset? LeaseExpiresAt,
    Guid? ClaimToken,
    string IdempotencyKey,
    Guid? ReplayId,
    DateTimeOffset CreatedAt,
    string? LastErrorCode)
{
    /// <summary>
    /// The destination circuit's generation when this row was claimed (card M4-04); 0 when the destination has no
    /// <c>destination_health</c> row yet. Its attempt's outcome counts toward the circuit only while this is still the
    /// current generation.
    /// </summary>
    public long CircuitGeneration { get; init; }

    /// <summary>
    /// When the row was last requeued from dead letters (card M4-06), on the database clock; null if never. A requeue
    /// restarts the maximum age, so it counts from here when set.
    /// </summary>
    public DateTimeOffset? RequeuedAt { get; init; }

    /// <summary>Where the subscription's maximum age counts from: the last requeue, or else the row's creation.</summary>
    public DateTimeOffset AgeFrom => RequeuedAt ?? CreatedAt;
}
