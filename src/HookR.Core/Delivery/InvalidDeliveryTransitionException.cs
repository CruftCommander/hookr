namespace HookR.Core.Delivery;

/// <summary>A delivery tried a move that <see cref="DeliveryStateMachine"/> does not allow.</summary>
public sealed class InvalidDeliveryTransitionException : InvalidOperationException
{
    /// <summary>Creates the exception for a rejected move.</summary>
    /// <param name="from">The state the row is in.</param>
    /// <param name="to">The state the move asked for.</param>
    public InvalidDeliveryTransitionException(DeliveryState from, DeliveryState to)
        : base($"A delivery cannot move from {from} to {to}.")
    {
        From = from;
        To = to;
    }

    /// <summary>The state the row is in.</summary>
    public DeliveryState From { get; }

    /// <summary>The state the move asked for.</summary>
    public DeliveryState To { get; }
}
