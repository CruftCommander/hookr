using HookR.Core.Delivery;

namespace HookR.Core.Storage;

/// <summary>
/// The dispatch path's read: what to send for one claimed delivery, and where (ADR 0008, decision 4). Kept apart from
/// <see cref="IOutboxStore"/>, so a claim never loads a payload.
/// </summary>
public interface IDeliveryContentReader
{
    /// <summary>
    /// Reads the stored event and its subscription's destination as they are now, so a changed destination applies to
    /// the next attempt.
    /// </summary>
    /// <param name="delivery">The claimed row.</param>
    /// <param name="cancellationToken">Fires when the attempt times out or the dispatcher stops.</param>
    /// <returns>The message to send, or null when the event is gone or the subscription was deleted.</returns>
    Task<DestinationMessage?> ReadAsync(OutboxDelivery delivery, CancellationToken cancellationToken);
}
