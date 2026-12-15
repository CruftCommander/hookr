using HookR.Core.Delivery;
using Shouldly;

namespace HookR.Core.Tests.Delivery;

public sealed class DispatcherOptionsTests
{
    [Fact]
    public void The_defaults_are_valid() => new DispatcherOptions().Validate().ShouldBeEmpty();

    [Fact]
    public void A_lease_of_exactly_the_attempt_timeout_plus_30_seconds_is_valid() =>
        new DispatcherOptions { AttemptTimeout = TimeSpan.FromSeconds(10), Lease = TimeSpan.FromSeconds(40) }.Validate().ShouldBeEmpty();

    [Fact]
    public void A_lease_shorter_than_the_attempt_timeout_plus_30_seconds_is_invalid() =>
        new DispatcherOptions { AttemptTimeout = TimeSpan.FromSeconds(10), Lease = TimeSpan.FromSeconds(40) - TimeSpan.FromTicks(1) }
            .Validate().ShouldHaveSingleItem().ShouldStartWith("HookR:Dispatcher:Lease (");

    [Fact]
    public void Every_non_positive_setting_is_named()
    {
        var errors = new DispatcherOptions
        {
            BatchSize = 0,
            MaxConcurrencyPerDestination = 0,
            Lease = TimeSpan.FromMinutes(5),
            AttemptTimeout = TimeSpan.Zero,
            PollInterval = TimeSpan.Zero,
        }.Validate();

        errors.ShouldBe(
        [
            "HookR:Dispatcher:BatchSize must be at least 1.",
            "HookR:Dispatcher:MaxConcurrencyPerDestination must be at least 1.",
            "HookR:Dispatcher:AttemptTimeout must be greater than zero.",
            "HookR:Dispatcher:PollInterval must be greater than zero.",
        ]);
    }

    [Fact]
    public void A_zero_lease_is_named_and_also_fails_the_margin()
    {
        var errors = new DispatcherOptions { Lease = TimeSpan.Zero }.Validate();

        errors.Count.ShouldBe(2);
        errors[0].ShouldBe("HookR:Dispatcher:Lease must be greater than zero.");
        errors[1].ShouldStartWith("HookR:Dispatcher:Lease (");
    }
}
