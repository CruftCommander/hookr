using HookR.Core.Routing;

namespace HookR.Core.Storage;

/// <summary>
/// The ingest path's view of <c>subscriptions</c>: one indexed read per event, with no cache (ADR 0008, decision 3).
/// </summary>
public interface ISubscriptionReader
{
    /// <summary>
    /// Returns the current tenant's subscriptions on one source, in id order: paused ones included, deleted ones never.
    /// Empty when there are none.
    /// </summary>
    /// <param name="source">The configured source name.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<IReadOnlyList<Subscription>> ListAsync(string source, CancellationToken cancellationToken);
}
