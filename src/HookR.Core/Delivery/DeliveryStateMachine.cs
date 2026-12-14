using System.Collections.Frozen;

namespace HookR.Core.Delivery;

/// <summary>
/// The one table of allowed outbox delivery transitions (card M4-01, plan Patterns item 1). Nothing else changes a
/// state: every store and dispatcher path checks its move here, and storage builds its state filters from
/// <see cref="SourcesOf"/>, so a retry, a replay, or a lease expiry cannot leave a row in an impossible state.
/// </summary>
/// <remarks>
/// <see cref="DeliveryState.Delivered"/>, <see cref="DeliveryState.Cancelled"/>, and <see cref="DeliveryState.Erased"/>
/// are terminal. Requeue applies only to <see cref="DeliveryState.DeadLettered"/>. A replay never moves a row; it
/// creates new rows in <see cref="DeliveryState.Pending"/>.
/// </remarks>
public static class DeliveryStateMachine
{
    /// <summary>Every allowed transition, with the plan step that makes it.</summary>
    public static IReadOnlyList<DeliveryTransition> Transitions { get; } =
    [
        // Claim (plan Request flow step 5): a due row, or a row whose lease expired, gets a new lease and claim token.
        new(DeliveryState.Pending, DeliveryState.Leased, "claim"),
        new(DeliveryState.Retrying, DeliveryState.Leased, "claim"),
        new(DeliveryState.Leased, DeliveryState.Leased, "reclaim after lease expiry"),

        // Complete (fenced by the claim token): the attempt's outcome.
        new(DeliveryState.Leased, DeliveryState.Delivered, "attempt succeeded"),
        new(DeliveryState.Leased, DeliveryState.Retrying, "attempt failed, attempts and age remain"),
        new(DeliveryState.Leased, DeliveryState.DeadLettered, "attempt failed, out of attempts or past maximum age"),

        // Maximum age: a row the claim never reaches (an open circuit, a paused subscription) dead-letters at its
        // next check without spending an attempt (plan Request flow step 6 and the scenario panel's outage story).
        new(DeliveryState.Pending, DeliveryState.DeadLettered, "past maximum age"),
        new(DeliveryState.Retrying, DeliveryState.DeadLettered, "past maximum age"),

        // Requeue (plan Admin API): only dead letters, attempt count reset, idempotency key kept.
        new(DeliveryState.DeadLettered, DeliveryState.Pending, "requeue"),

        // Subscription deleted: every undelivered row is cancelled, and a leased row's claim token is replaced so the
        // in-flight attempt fails the fencing check. Dead letters are included so a requeue cannot send to a deleted
        // subscription.
        new(DeliveryState.Pending, DeliveryState.Cancelled, "subscription deleted"),
        new(DeliveryState.Leased, DeliveryState.Cancelled, "subscription deleted"),
        new(DeliveryState.Retrying, DeliveryState.Cancelled, "subscription deleted"),
        new(DeliveryState.DeadLettered, DeliveryState.Cancelled, "subscription deleted"),

        // Event erased: same set, so neither a retry nor a requeue can send erased data.
        new(DeliveryState.Pending, DeliveryState.Erased, "event erased"),
        new(DeliveryState.Leased, DeliveryState.Erased, "event erased"),
        new(DeliveryState.Retrying, DeliveryState.Erased, "event erased"),
        new(DeliveryState.DeadLettered, DeliveryState.Erased, "event erased"),
    ];

    private static readonly FrozenSet<(DeliveryState From, DeliveryState To)> Allowed =
        Transitions.Select(transition => (transition.From, transition.To)).ToFrozenSet();

    /// <summary>Whether <paramref name="from"/> may move to <paramref name="to"/>.</summary>
    public static bool IsAllowed(DeliveryState from, DeliveryState to) => Allowed.Contains((from, to));

    /// <summary>Returns <paramref name="to"/> when the move is allowed.</summary>
    /// <exception cref="InvalidDeliveryTransitionException">The table does not allow the move.</exception>
    public static DeliveryState Transition(DeliveryState from, DeliveryState to) =>
        IsAllowed(from, to) ? to : throw new InvalidDeliveryTransitionException(from, to);

    /// <summary>Whether no transition leaves <paramref name="state"/>.</summary>
    public static bool IsTerminal(DeliveryState state) => !Transitions.Any(transition => transition.From == state);

    /// <summary>
    /// The states that may move to <paramref name="to"/>, in enum order, for a store's <c>WHERE state IN (...)</c>
    /// filter.
    /// </summary>
    public static IReadOnlyList<DeliveryState> SourcesOf(DeliveryState to) =>
        Enum.GetValues<DeliveryState>().Where(from => IsAllowed(from, to)).ToArray();
}

/// <summary>One allowed move and the plan step that makes it.</summary>
/// <param name="From">The state the row is in.</param>
/// <param name="To">The state the row moves to.</param>
/// <param name="Trigger">What causes the move, for docs and logs.</param>
public sealed record DeliveryTransition(DeliveryState From, DeliveryState To, string Trigger);
