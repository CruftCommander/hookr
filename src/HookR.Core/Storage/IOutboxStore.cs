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
    /// <see cref="DeliveryState.Leased"/> with an expired lease), skipping rows another dispatcher holds, rows whose
    /// subscription is paused or deleted (card P-07), and rows whose destination circuit is not closed (card M4-04).
    /// A skipped row spends no attempt, and a paused or deleted subscription's circuit gets no probe. A destination
    /// whose open circuit has waited out its open time, or whose half-open probe lease expired, gets exactly one probe
    /// row: the claim takes the probe with a conditional update on the locked <c>destination_health</c> row, so
    /// concurrent dispatchers cannot both take it. Every other destination is claimed under its locked
    /// <c>destination_health</c> row, taking at most its concurrency cap minus its unexpired leases (the bulkhead, card
    /// M4-05); a destination another dispatcher is claiming is skipped this time. Each claimed row becomes <see
    /// cref="DeliveryState.Leased"/> with a lease of <paramref name="lease"/>, a new claim token, and its attempt count
    /// raised by one, and carries its subscription's limits.
    /// </summary>
    /// <param name="maxCount">The most rows to claim.</param>
    /// <param name="lease">How long the claim holds; validated at startup to exceed the attempt timeout by 30 seconds.</param>
    /// <param name="defaultMaxConcurrency">
    /// The cap for a destination whose <c>destination_health.max_concurrency</c> is null: the most unexpired leases it
    /// may have at once.
    /// </param>
    /// <param name="cancellationToken">Cancels the claim.</param>
    Task<IReadOnlyList<OutboxDelivery>> ClaimAsync(int maxCount, TimeSpan lease, int defaultMaxConcurrency, CancellationToken cancellationToken);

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

    /// <summary>
    /// Counts one attempt's outcome toward its destination's circuit (card M4-04): locks the destination's
    /// <c>destination_health</c> row (creating it closed at generation 0 if missing), applies
    /// <see cref="DestinationCircuit.ApplyOutcome"/> on the database clock, and writes the result. When a half-open
    /// circuit closes, the destination's due rows are released with next attempt times spread by
    /// <see cref="DestinationCircuit.ReleaseDelays"/>. Call it only for an attempt whose completion was recorded.
    /// </summary>
    /// <param name="report">The destination, the generation the row was claimed under, and whether the attempt succeeded.</param>
    /// <param name="options">The circuit settings.</param>
    /// <param name="random">The jitter source for released rows.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>The destination's circuit after the report.</returns>
    Task<DestinationHealth> ReportOutcomeAsync(CircuitReport report, CircuitOptions options, Random random, CancellationToken cancellationToken);
}

/// <summary>One attempt's outcome, as the circuit sees it.</summary>
/// <param name="SubscriptionId">The delivery's subscription; its destination key is <see cref="DestinationCircuit.KeyFor"/>.</param>
/// <param name="Generation">The <see cref="OutboxDelivery.CircuitGeneration"/> the row was claimed under.</param>
/// <param name="Succeeded">Whether the attempt succeeded.</param>
public sealed record CircuitReport(Guid SubscriptionId, long Generation, bool Succeeded);

/// <summary>What one attempt leaves on its outbox row.</summary>
/// <param name="State">
/// <see cref="DeliveryState.Delivered"/>, <see cref="DeliveryState.Retrying"/>, or
/// <see cref="DeliveryState.DeadLettered"/>; the state machine (card M4-01) rejects anything else.
/// </param>
/// <param name="RetryAfter">For a retry, how long after now (database clock) the next attempt may run; otherwise null.</param>
/// <param name="LastErrorCode">A short failure code; null on success.</param>
public sealed record DeliveryOutcome(DeliveryState State, TimeSpan? RetryAfter, string? LastErrorCode);
