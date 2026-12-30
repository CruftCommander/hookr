using HookR.Core.Routing;

namespace HookR.Core.Storage;

/// <summary>
/// The admin API's view of <c>subscriptions</c>. It adds the writes to <see cref="ISubscriptionReader"/>, so the ingest
/// path never depends on them. Every call runs in one tenant transaction, so row-level security applies. The caller
/// validates a subscription first: the store checks no pattern, filter, or destination.
/// </summary>
public interface ISubscriptionStore : ISubscriptionReader
{
    /// <summary>
    /// Returns every subscription of the current tenant, in id order, whatever its source: paused ones included, deleted
    /// ones never. It also finds one whose source is no longer configured.
    /// </summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<IReadOnlyList<Subscription>> ListAllAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Writes a new subscription. It receives events accepted from then on. An older event reaches it only through a
    /// filtered replay that names it (ADR 0008, decision 3).
    /// </summary>
    /// <param name="subscription">The subscription, with a new version 7 GUID as its id.</param>
    /// <param name="cancellationToken">Cancels the write; nothing is committed when it fires before the commit.</param>
    Task CreateAsync(Subscription subscription, CancellationToken cancellationToken);

    /// <summary>Returns one subscription, or null when the tenant has none with that id or it was deleted.</summary>
    /// <param name="id">The subscription.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<Subscription?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces every field except the id and <see cref="Subscription.CreatedAt"/>. The last write wins. Deliveries
    /// already written stay with the subscription, even when the new patterns no longer match them.
    /// </summary>
    /// <param name="subscription">The subscription as it should be.</param>
    /// <param name="cancellationToken">Cancels the write; nothing is committed when it fires before the commit.</param>
    /// <returns>False, with nothing changed, when the tenant has no such subscription or it was deleted.</returns>
    Task<bool> UpdateAsync(Subscription subscription, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes one subscription for good and cancels its unfinished deliveries in the same transaction: every row whose
    /// state may move to <see cref="Delivery.DeliveryState.Cancelled"/> does, with a new claim token, so a running
    /// attempt cannot complete. The row itself stays, marked deleted, because past deliveries refer to it.
    /// </summary>
    /// <param name="id">The subscription.</param>
    /// <param name="cancellationToken">Cancels the write; nothing is committed when it fires before the commit.</param>
    /// <returns>False, with nothing changed, when the tenant has no such subscription or it was already deleted.</returns>
    Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken);
}
