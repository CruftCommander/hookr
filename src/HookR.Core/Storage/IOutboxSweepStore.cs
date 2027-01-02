using HookR.Core.Delivery;

namespace HookR.Core.Storage;

/// <summary>
/// Ends deliveries that no claim will ever end (card P-08). The dispatcher checks a row's age only when it claims the
/// row, and it claims none behind an open circuit or a paused subscription, and none of a deleted one. Every time
/// comparison uses the database clock.
/// </summary>
public interface IOutboxSweepStore
{
    /// <summary>
    /// Takes up to <paramref name="maxCount"/> waiting rows (<see cref="DeliveryState.Pending"/> or
    /// <see cref="DeliveryState.Retrying"/>) and ends them. A row past its subscription's maximum age, counted from its
    /// last requeue or else its creation, becomes <see cref="DeliveryState.DeadLettered"/> with the code
    /// <see cref="Dispatcher.MaxAgeErrorCode"/>. A row of a deleted subscription becomes
    /// <see cref="DeliveryState.Cancelled"/>, whatever its age. No attempt is counted and no circuit changes. Rows that
    /// another transaction holds are skipped, and a <see cref="DeliveryState.Leased"/> row is never touched, so a sweep
    /// waits for no dispatcher.
    /// </summary>
    /// <param name="maxCount">The most rows to end in this call.</param>
    /// <param name="cancellationToken">Cancels the write; nothing is committed when it fires before the commit.</param>
    Task<SweepResult> SweepAsync(int maxCount, CancellationToken cancellationToken);
}

/// <summary>What one sweep did.</summary>
/// <param name="DeadLettered">Rows that were past their maximum age.</param>
/// <param name="Cancelled">Rows whose subscription was deleted.</param>
public sealed record SweepResult(int DeadLettered, int Cancelled)
{
    /// <summary>Every row the sweep ended.</summary>
    public int Total => DeadLettered + Cancelled;
}
