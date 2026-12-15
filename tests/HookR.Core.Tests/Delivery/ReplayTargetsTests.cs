using HookR.Core.Delivery;
using Shouldly;

namespace HookR.Core.Tests.Delivery;

public sealed class ReplayTargetsTests
{
    private static readonly Guid A = new("00000000-0000-7000-8000-00000000000a");
    private static readonly Guid B = new("00000000-0000-7000-8000-00000000000b");
    private static readonly Guid C = new("00000000-0000-7000-8000-00000000000c");

    [Fact]
    public void Select_returns_each_subscription_once_in_id_order_whatever_its_rows_states()
    {
        var targets = ReplayTargets.Select(
        [
            (C, DeliveryState.Delivered),
            (A, DeliveryState.DeadLettered),
            (A, DeliveryState.Pending),
            (B, DeliveryState.Leased),
            (C, DeliveryState.Retrying),
        ]);

        targets.ShouldBe([A, B, C]);
    }

    [Fact]
    public void Select_skips_a_subscription_with_a_cancelled_row() =>
        ReplayTargets.Select([(A, DeliveryState.Delivered), (B, DeliveryState.Delivered), (B, DeliveryState.Cancelled)])
            .ShouldBe([A]);

    [Fact]
    public void Select_returns_nothing_when_any_row_was_erased() =>
        ReplayTargets.Select([(A, DeliveryState.Delivered), (B, DeliveryState.Erased)]).ShouldBeEmpty();

    [Fact]
    public void Select_returns_nothing_for_an_event_with_no_rows() =>
        ReplayTargets.Select([]).ShouldBeEmpty();

    [Fact]
    public void Select_rejects_null() =>
        Should.Throw<ArgumentNullException>(() => ReplayTargets.Select(null!));
}
