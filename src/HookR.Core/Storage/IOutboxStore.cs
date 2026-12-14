using HookR.Core.Delivery;

namespace HookR.Core.Storage;

/// <summary>
/// The dispatcher's view of <c>outbox_deliveries</c>: leased claims with fencing. Every time comparison uses the
/// database clock, never the application's, so dispatchers on different hosts agree on when a lease ends.
/// </summary>
public interface IOutboxStore
{
    /// <summary>
    /// Claims up to <paramref name="maxCount"/> deliveries that are due (<see cref="DeliveryState.Pending"/> or
    /// <see cref="DeliveryState.Retrying"/> with a next attempt time not after now, or
    /// <see cref="DeliveryState.Leased"/> with an expired lease), skipping rows another dispatcher holds. Each claimed
    /// row becomes <see cref="DeliveryState.Leased"/> with a lease of <paramref name="lease"/>, a new claim token, and
    /// its attempt count raised by one.
    /// </summary>
    /// <param name="maxCount">The most rows to claim.</param>
    /// <param name="lease">How long the claim holds; validated at startup to exceed the attempt timeout by 30 seconds.</param>
    /// <param name="cancellationToken">Cancels the claim.</param>
    Task<IReadOnlyList<OutboxDelivery>> ClaimAsync(int maxCount, TimeSpan lease, CancellationToken cancellationToken);

    /// <summary>
    /// Records the outcome of one attempt, but only while <paramref name="claimToken"/> is still the row's token and its
    /// lease has not expired (fencing). Returns false, and changes nothing, when the lease expired or was lost to another
    /// dispatcher, a cancellation, or an erasure.
    /// </summary>
    /// <param name="deliveryId">The delivery attempted.</param>
    /// <param name="claimToken">The token from the claim that made the attempt.</param>
    /// <param name="outcome">The state, next attempt time, and error code to record.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task<bool> CompleteAsync(Guid deliveryId, Guid claimToken, DeliveryOutcome outcome, CancellationToken cancellationToken);
}

/// <summary>What one attempt leaves on its outbox row.</summary>
/// <param name="State">
/// <see cref="DeliveryState.Delivered"/>, <see cref="DeliveryState.Retrying"/>, or
/// <see cref="DeliveryState.DeadLettered"/>; the state machine (card M4-01) rejects anything else.
/// </param>
/// <param name="RetryAfter">For a retry, how long after now (database clock) the next attempt may run; otherwise null.</param>
/// <param name="LastErrorCode">A short failure code; null on success.</param>
public sealed record DeliveryOutcome(DeliveryState State, TimeSpan? RetryAfter, string? LastErrorCode);
