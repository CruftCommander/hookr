namespace HookR.Core.Storage;

/// <summary>
/// Brings deliveries back after they finished or failed (card M4-06): replay of one event, and bulk requeue of dead
/// letters. Kept apart from <see cref="IOutboxStore"/>, which is the dispatcher's port; these calls come from the admin
/// API. Every call runs in one tenant transaction, so row-level security applies.
/// </summary>
public interface IDeliveryRecoveryStore
{
    /// <summary>
    /// Re-delivers one event in redeliver mode: writes one new <see cref="Delivery.DeliveryState.Pending"/> row, due now
    /// on the database clock, for each subscription the event was delivered to, with <paramref name="replayId"/> set and
    /// the event's idempotency key (its id), so a subscriber that already processed it sees a duplicate. A subscription
    /// with a <see cref="Delivery.DeliveryState.Cancelled"/> row for the event was deleted and gets no new row. An event
    /// with an <see cref="Delivery.DeliveryState.Erased"/> row was erased and is not replayed.
    /// </summary>
    /// <param name="eventId">The inbox event to replay.</param>
    /// <param name="replayId">The replay's id, a version 7 GUID; stored on every row it writes.</param>
    /// <param name="cancellationToken">Cancels the write; nothing is committed when it fires before the commit.</param>
    Task<ReplayResult> ReplayAsync(Guid eventId, Guid replayId, CancellationToken cancellationToken);

    /// <summary>Counts the <see cref="Delivery.DeliveryState.DeadLettered"/> rows that match <paramref name="filter"/>, changing nothing.</summary>
    /// <param name="filter">Which dead letters; an empty filter matches all of them.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<int> CountDeadLettersAsync(DeadLetterFilter filter, CancellationToken cancellationToken);

    /// <summary>
    /// Moves every <see cref="Delivery.DeliveryState.DeadLettered"/> row that matches <paramref name="filter"/> back to
    /// <see cref="Delivery.DeliveryState.Pending"/>, due now on the database clock, with its attempt count reset to zero
    /// and its idempotency key kept. Rows in any other state never change.
    /// </summary>
    /// <param name="filter">Which dead letters; an empty filter matches all of them.</param>
    /// <param name="cancellationToken">Cancels the write; nothing is committed when it fires before the commit.</param>
    /// <returns>How many rows moved.</returns>
    Task<int> RequeueAsync(DeadLetterFilter filter, CancellationToken cancellationToken);
}

/// <summary>
/// Selects dead letters. Every property that is set must match; the time range is over the event's
/// <c>received_at</c>, from inclusive and to exclusive.
/// </summary>
/// <param name="SubscriptionId">Only this subscription's rows.</param>
/// <param name="Source">Only events from this configured source.</param>
/// <param name="Type">Only events of this CloudEvents type, matched exactly.</param>
/// <param name="ReceivedFrom">Only events received at or after this time.</param>
/// <param name="ReceivedTo">Only events received before this time.</param>
public sealed record DeadLetterFilter(
    Guid? SubscriptionId = null,
    string? Source = null,
    string? Type = null,
    DateTimeOffset? ReceivedFrom = null,
    DateTimeOffset? ReceivedTo = null);

/// <summary>The outcome of <see cref="IDeliveryRecoveryStore.ReplayAsync"/>.</summary>
/// <param name="Status">What happened.</param>
/// <param name="DeliveryCount">How many new rows were written; zero unless <see cref="ReplayStatus.Replayed"/>.</param>
public sealed record ReplayResult(ReplayStatus Status, int DeliveryCount);

/// <summary>Why a replay did or did not write rows.</summary>
public enum ReplayStatus
{
    /// <summary>New rows were written.</summary>
    Replayed,

    /// <summary>The tenant has no event with that id.</summary>
    NotFound,

    /// <summary>The event exists but has no subscription left to deliver to, or it was erased; nothing was written.</summary>
    NothingToReplay,
}
