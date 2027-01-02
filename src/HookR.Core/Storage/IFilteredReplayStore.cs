namespace HookR.Core.Storage;

/// <summary>
/// Sends many stored events again (card P-19, ADR 0008 decision 3). With <see cref="ReplayFilter.SubscriptionId"/>, only
/// that subscription gets them: every event that it matches now, whether or not it got the event before. This is how a
/// new subscriber catches up. Without one, each event goes again to the subscriptions it already went to, as in
/// <see cref="IDeliveryRecoveryStore.ReplayAsync"/>.
/// <para>
/// A deleted subscription gets nothing, a paused one's deliveries wait, and an event with an
/// <see cref="Delivery.DeliveryState.Erased"/> delivery is left out. Nothing can erase an event yet. The card that adds
/// erasure also has to mark an erased event that never had a delivery, and leave it out here.
/// </para>
/// </summary>
public interface IFilteredReplayStore
{
    /// <summary>Counts the deliveries that <see cref="ReplayAsync"/> would write, changing nothing. There is no limit here.</summary>
    /// <param name="filter">Which events, and for which subscription.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<FilteredReplayResult> CountAsync(ReplayFilter filter, CancellationToken cancellationToken);

    /// <summary>
    /// Writes one <see cref="Delivery.DeliveryState.Pending"/> delivery for each event and subscription, due now on the
    /// database clock, all in one transaction. Each has <paramref name="replayId"/> and the event's own idempotency key, so
    /// a subscriber that already processed the event sees a duplicate. A second call writes them all again.
    /// </summary>
    /// <param name="filter">Which events, and for which subscription.</param>
    /// <param name="replayId">The replay's id, a version 7 GUID.</param>
    /// <param name="maxDeliveries">The most deliveries to write. When more match, nothing is written.</param>
    /// <param name="cancellationToken">Cancels the write; nothing is committed when it fires before the commit.</param>
    Task<FilteredReplayResult> ReplayAsync(ReplayFilter filter, Guid replayId, int maxDeliveries, CancellationToken cancellationToken);
}

/// <summary>Selects events to replay. Every property that is set must match.</summary>
/// <param name="ReceivedFrom">Only events received at or after this time.</param>
/// <param name="ReceivedTo">Only events received before this time.</param>
/// <param name="SubscriptionId">Send to this subscription alone, by its source, patterns, and attribute filter.</param>
/// <param name="Source">Only events from this configured source.</param>
/// <param name="Type">Only events of this CloudEvents type, matched exactly.</param>
public sealed record ReplayFilter(
    DateTimeOffset ReceivedFrom,
    DateTimeOffset ReceivedTo,
    Guid? SubscriptionId = null,
    string? Source = null,
    string? Type = null);

/// <summary>The outcome of a call to <see cref="IFilteredReplayStore"/>.</summary>
/// <param name="Status">What happened.</param>
/// <param name="Count">How many deliveries matched; written only when <see cref="FilteredReplayStatus.Replayed"/>.</param>
public sealed record FilteredReplayResult(FilteredReplayStatus Status, int Count);

/// <summary>What a filtered replay did.</summary>
public enum FilteredReplayStatus
{
    /// <summary>The matches were counted, and nothing was written.</summary>
    Counted,

    /// <summary>One delivery was written for each match, which may be none.</summary>
    Replayed,

    /// <summary>More deliveries matched than one call may write, so nothing was written.</summary>
    TooMany,

    /// <summary>The tenant has no subscription with the id in the filter, or it was deleted.</summary>
    SubscriptionNotFound,
}
