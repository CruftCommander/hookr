namespace HookR.Core.Delivery;

/// <summary>
/// Which subscriptions a redeliver-mode replay of one event writes rows for (card M4-06), decided from the event's
/// existing outbox rows: every subscription the event went to, except one with a <see cref="DeliveryState.Cancelled"/>
/// row (its subscription was deleted), and none at all when any row is <see cref="DeliveryState.Erased"/> (the event
/// was erased). Both stores call this, so they cannot disagree.
/// </summary>
public static class ReplayTargets
{
    /// <summary>Picks the subscriptions to replay to, in id order.</summary>
    /// <param name="rows">The event's outbox rows: subscription and state.</param>
    public static IReadOnlyList<Guid> Select(IEnumerable<(Guid SubscriptionId, DeliveryState State)> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var bySubscription = rows.ToLookup(row => row.SubscriptionId, row => row.State);
        if (bySubscription.Any(states => states.Contains(DeliveryState.Erased)))
        {
            return [];
        }

        return [.. bySubscription
            .Where(states => !states.Contains(DeliveryState.Cancelled))
            .Select(states => states.Key)
            .Order()];
    }
}
