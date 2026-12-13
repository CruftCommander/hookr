namespace HookR.Core.Storage;

/// <summary>Writes accepted webhooks. The only writer of <c>inbox_events</c> on the request path.</summary>
public interface IInboxStore
{
    /// <summary>
    /// Writes the inbox row and one outbox row per matching subscription in one transaction, then commits. Every
    /// outbox row starts <see cref="Delivery.DeliveryState.Pending"/> with no attempts and a next attempt time of now
    /// on the database clock. When the tenant already has an event with the same source and dedup key, writes nothing
    /// and returns <see cref="AcceptResult.Duplicate"/>, which the caller still answers with <c>202 Accepted</c>.
    /// </summary>
    /// <param name="inboxEvent">The event to store.</param>
    /// <param name="subscriptionIds">The subscriptions that match it; may be empty, which still stores the event.</param>
    /// <param name="cancellationToken">Cancels the write; nothing is committed when it fires before the commit.</param>
    Task<AcceptResult> AcceptAsync(
        InboxEvent inboxEvent,
        IReadOnlyList<Guid> subscriptionIds,
        CancellationToken cancellationToken);
}

/// <summary>The outcome of <see cref="IInboxStore.AcceptAsync"/>.</summary>
public enum AcceptResult
{
    /// <summary>The event and its deliveries were written.</summary>
    Accepted,

    /// <summary>The event was already stored; nothing was written.</summary>
    Duplicate,
}
