namespace HookR.Core.Delivery;

/// <summary>
/// Sends to one kind of destination (ADR 0008, decision 4). The dispatcher knows only <see cref="IDeliverySink"/>; the
/// router behind it reads the message and picks the sink whose <see cref="Kind"/> matches the destination's.
/// </summary>
public interface IDestinationSink
{
    /// <summary>The kind it serves, for example <c>http</c>. Each kind has exactly one sink.</summary>
    string Kind { get; }

    /// <summary>Makes one attempt. It never retries: the retry lives on the outbox row.</summary>
    /// <param name="message">What to send, and where.</param>
    /// <param name="cancellationToken">Fires when the attempt times out or the dispatcher stops; stop promptly.</param>
    /// <returns>What happened. Throwing counts as a failed attempt with the code <c>sink_error</c>.</returns>
    Task<DeliveryAttemptResult> SendAsync(DestinationMessage message, CancellationToken cancellationToken);
}
