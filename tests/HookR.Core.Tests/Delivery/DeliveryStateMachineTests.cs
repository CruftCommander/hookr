using HookR.Core.Delivery;
using Shouldly;
using static HookR.Core.Delivery.DeliveryState;

namespace HookR.Core.Tests.Delivery;

public sealed class DeliveryStateMachineTests
{
    // The expected table, written out independently of the code. Rows are From, columns are To, in enum order:
    // Pending, Leased, Delivered, Retrying, DeadLettered, Cancelled, Erased.
    private static readonly bool[,] Expected =
    {
        //               Pend   Lease  Deliv  Retry  Dead   Cancl  Erase
        /* Pending */  { false, true,  false, false, true,  true,  true },
        /* Leased */   { false, true,  true,  true,  true,  true,  true },
        /* Delivered */{ false, false, false, false, false, false, false },
        /* Retrying */ { false, true,  false, false, true,  true,  true },
        /* DeadLetter*/{ true,  false, false, false, false, true,  true },
        /* Cancelled */{ false, false, false, false, false, false, false },
        /* Erased */   { false, false, false, false, false, false, false },
    };

    public static TheoryData<DeliveryState, DeliveryState> AllPairs()
    {
        var data = new TheoryData<DeliveryState, DeliveryState>();
        foreach (var from in Enum.GetValues<DeliveryState>())
        {
            foreach (var to in Enum.GetValues<DeliveryState>())
            {
                data.Add(from, to);
            }
        }

        return data;
    }

    [Fact]
    public void There_are_seven_states_and_49_pairs()
    {
        Enum.GetValues<DeliveryState>().Length.ShouldBe(7);
        AllPairs().Count.ShouldBe(49);
    }

    [Theory]
    [MemberData(nameof(AllPairs))]
    public void Every_pair_is_allowed_or_rejected_as_the_table_says(DeliveryState from, DeliveryState to)
    {
        var allowed = Expected[(int)from, (int)to];

        DeliveryStateMachine.IsAllowed(from, to).ShouldBe(allowed);
        if (allowed)
        {
            DeliveryStateMachine.Transition(from, to).ShouldBe(to);
        }
        else
        {
            var error = Should.Throw<InvalidDeliveryTransitionException>(() => DeliveryStateMachine.Transition(from, to));
            error.From.ShouldBe(from);
            error.To.ShouldBe(to);
            error.Message.ShouldBe($"A delivery cannot move from {from} to {to}.");
        }
    }

    [Theory]
    [InlineData(Delivered, true)]
    [InlineData(Cancelled, true)]
    [InlineData(Erased, true)]
    [InlineData(Pending, false)]
    [InlineData(Leased, false)]
    [InlineData(Retrying, false)]
    [InlineData(DeadLettered, false)]
    public void Only_Delivered_Cancelled_and_Erased_are_terminal(DeliveryState state, bool terminal) =>
        DeliveryStateMachine.IsTerminal(state).ShouldBe(terminal);

    [Fact]
    public void Requeue_to_Pending_applies_only_to_DeadLettered() =>
        DeliveryStateMachine.SourcesOf(Pending).ShouldBe([DeadLettered]);

    [Fact]
    public void A_claim_takes_Pending_Retrying_or_an_expired_lease() =>
        DeliveryStateMachine.SourcesOf(Leased).ShouldBe([Pending, Leased, Retrying]);

    [Fact]
    public void Only_a_leased_row_completes_as_Delivered() =>
        DeliveryStateMachine.SourcesOf(Delivered).ShouldBe([Leased]);

    [Fact]
    public void The_table_has_no_duplicate_and_every_transition_names_a_trigger()
    {
        DeliveryStateMachine.Transitions.Select(t => (t.From, t.To)).Distinct().Count()
            .ShouldBe(DeliveryStateMachine.Transitions.Count);
        DeliveryStateMachine.Transitions.ShouldAllBe(t => !string.IsNullOrWhiteSpace(t.Trigger));
    }
}
