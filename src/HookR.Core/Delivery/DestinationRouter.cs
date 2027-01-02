using HookR.Core.Storage;

namespace HookR.Core.Delivery;

/// <summary>
/// The dispatcher's one sink (ADR 0008, decision 4). For each attempt it reads the event and the subscription's current
/// destination, then hands both to the sink for that kind. So a changed destination applies to the next attempt.
/// </summary>
public sealed class DestinationRouter(IDeliveryContentReader reader, DestinationSinkCatalog sinks) : IDeliverySink
{
    /// <summary>The code recorded when nothing in this host serves the destination.</summary>
    public const string NoSinkErrorCode = "no_sink";

    /// <summary>The code recorded when the event is gone, or its subscription was deleted after the claim.</summary>
    public const string ContentMissingErrorCode = "content_missing";

    /// <inheritdoc />
    public async Task<DeliveryAttemptResult> DeliverAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        var message = await reader.ReadAsync(delivery, cancellationToken).ConfigureAwait(false);
        if (message is null)
        {
            return DeliveryAttemptResult.Failure(ContentMissingErrorCode);
        }

        return sinks.Find(message.Destination.Kind) is { } sink
            ? await sink.SendAsync(message, cancellationToken).ConfigureAwait(false)
            : DeliveryAttemptResult.Failure(NoSinkErrorCode);
    }
}
