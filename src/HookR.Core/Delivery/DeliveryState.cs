namespace HookR.Core.Delivery;

/// <summary>
/// Where one outbox delivery stands. Stored by name, so adding a state never renumbers a stored row. The allowed
/// transitions live in one table (card M4-01); nothing else changes a state.
/// </summary>
public enum DeliveryState
{
    /// <summary>Waiting for its first claim.</summary>
    Pending,

    /// <summary>Claimed by one dispatcher under a lease and a claim token.</summary>
    Leased,

    /// <summary>The destination accepted it. Terminal.</summary>
    Delivered,

    /// <summary>An attempt failed; waiting for its next attempt time.</summary>
    Retrying,

    /// <summary>Out of attempts or past its maximum age. Only a requeue brings it back.</summary>
    DeadLettered,

    /// <summary>Its subscription was deleted before delivery. Terminal.</summary>
    Cancelled,

    /// <summary>Its event was erased on request. Terminal.</summary>
    Erased,
}
