using HookR.Core.Delivery;
using Shouldly;

namespace HookR.Core.Tests.Delivery;

public sealed class DestinationCircuitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 3, 0, 0, TimeSpan.Zero);
    private static readonly CircuitOptions Options = new() { FailureThreshold = 3, Window = TimeSpan.FromMinutes(1), OpenDuration = TimeSpan.FromSeconds(30) };

    [Fact]
    public void A_closed_circuit_opens_at_the_failure_threshold_with_a_new_generation()
    {
        var health = DestinationHealth.New("d", Now);

        health = DestinationCircuit.ApplyOutcome(health, 0, false, Now, Options);
        health = DestinationCircuit.ApplyOutcome(health, 0, false, Now.AddSeconds(1), Options);
        health.State.ShouldBe(CircuitState.Closed);
        health.WindowFailures.ShouldBe(2);

        health = DestinationCircuit.ApplyOutcome(health, 0, false, Now.AddSeconds(2), Options);

        health.State.ShouldBe(CircuitState.Open);
        health.Generation.ShouldBe(1);
        health.OpenUntil.ShouldBe(Now.AddSeconds(32));
        health.WindowFailures.ShouldBe(0);
    }

    [Fact]
    public void Successes_count_and_never_open_the_circuit()
    {
        var health = DestinationHealth.New("d", Now);
        for (var i = 0; i < 10; i++)
        {
            health = DestinationCircuit.ApplyOutcome(health, 0, true, Now, Options);
        }

        health.State.ShouldBe(CircuitState.Closed);
        health.WindowSuccesses.ShouldBe(10);
    }

    [Fact]
    public void Failures_in_an_old_window_are_forgotten()
    {
        var health = DestinationHealth.New("d", Now);
        health = DestinationCircuit.ApplyOutcome(health, 0, false, Now, Options);
        health = DestinationCircuit.ApplyOutcome(health, 0, false, Now, Options);

        health = DestinationCircuit.ApplyOutcome(health, 0, false, Now + Options.Window, Options);

        health.State.ShouldBe(CircuitState.Closed);
        health.WindowFailures.ShouldBe(1);
        health.WindowStartedAt.ShouldBe(Now + Options.Window);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_late_report_from_a_previous_generation_neither_closes_nor_reopens(bool succeeded)
    {
        var open = Opened();
        var halfOpen = DestinationCircuit.TakeProbe(open, Now.AddMinutes(1), TimeSpan.FromMinutes(1));

        DestinationCircuit.ApplyOutcome(open, 0, succeeded, Now.AddMinutes(1), Options).ShouldBe(open);
        DestinationCircuit.ApplyOutcome(halfOpen, open.Generation, succeeded, Now.AddMinutes(1), Options).ShouldBe(halfOpen);
    }

    [Fact]
    public void An_outcome_while_open_changes_nothing() =>
        DestinationCircuit.ApplyOutcome(Opened(), 1, false, Now, Options).ShouldBe(Opened());

    [Fact]
    public void The_probe_is_available_only_once_the_open_wait_ends_or_a_probe_lease_expires()
    {
        var open = Opened();

        DestinationCircuit.CanTakeProbe(open, open.OpenUntil!.Value.AddTicks(-1)).ShouldBeFalse();
        DestinationCircuit.CanTakeProbe(open, open.OpenUntil!.Value).ShouldBeTrue();

        var probing = DestinationCircuit.TakeProbe(open, open.OpenUntil!.Value, TimeSpan.FromMinutes(1));
        probing.State.ShouldBe(CircuitState.HalfOpen);
        probing.Generation.ShouldBe(open.Generation + 1);
        probing.OpenUntil.ShouldBeNull();
        DestinationCircuit.CanTakeProbe(probing, open.OpenUntil!.Value.AddSeconds(59)).ShouldBeFalse();
        DestinationCircuit.CanTakeProbe(probing, open.OpenUntil!.Value.AddMinutes(1)).ShouldBeTrue();
        DestinationCircuit.CanTakeProbe(DestinationHealth.New("d", Now), Now).ShouldBeFalse();
    }

    [Fact]
    public void A_circuit_missing_its_open_time_or_probe_lease_admits_a_probe_instead_of_staying_stuck()
    {
        DestinationCircuit.CanTakeProbe(Opened() with { OpenUntil = null }, Now).ShouldBeTrue();
        DestinationCircuit.CanTakeProbe(Opened() with { State = CircuitState.HalfOpen, ProbeLeaseExpiresAt = null }, Now).ShouldBeTrue();
    }

    [Fact]
    public void A_successful_probe_closes_the_circuit_and_a_failed_one_reopens_it()
    {
        var probing = DestinationCircuit.TakeProbe(Opened(), Now.AddMinutes(1), TimeSpan.FromMinutes(1));

        var closed = DestinationCircuit.ApplyOutcome(probing, probing.Generation, true, Now.AddMinutes(1), Options);
        closed.State.ShouldBe(CircuitState.Closed);
        closed.Generation.ShouldBe(probing.Generation + 1);
        closed.ProbeLeaseExpiresAt.ShouldBeNull();

        var reopened = DestinationCircuit.ApplyOutcome(probing, probing.Generation, false, Now.AddMinutes(1), Options);
        reopened.State.ShouldBe(CircuitState.Open);
        reopened.Generation.ShouldBe(probing.Generation + 1);
        reopened.OpenUntil.ShouldBe(Now.AddMinutes(1) + Options.OpenDuration);
    }

    [Fact]
    public void Released_rows_get_spread_out_delays_within_the_jitter()
    {
        var delays = DestinationCircuit.ReleaseDelays(20, Options, new Random(20261215));

        delays.Count.ShouldBe(20);
        delays.Distinct().Count().ShouldBe(20);
        delays.ShouldAllBe(d => d >= TimeSpan.Zero && d < Options.ReleaseJitter);
        DestinationCircuit.ReleaseDelays(0, Options, new Random(1)).ShouldBeEmpty();
    }

    [Fact]
    public void Arguments_are_checked()
    {
        Should.Throw<ArgumentNullException>(() => DestinationCircuit.ApplyOutcome(null!, 0, true, Now, Options));
        Should.Throw<ArgumentNullException>(() => DestinationCircuit.ApplyOutcome(DestinationHealth.New("d", Now), 0, true, Now, null!));
        Should.Throw<ArgumentNullException>(() => DestinationCircuit.CanTakeProbe(null!, Now));
        Should.Throw<ArgumentNullException>(() => DestinationCircuit.TakeProbe(null!, Now, TimeSpan.FromSeconds(1)));
        Should.Throw<ArgumentOutOfRangeException>(() => DestinationCircuit.ReleaseDelays(-1, Options, new Random(1)));
        Should.Throw<ArgumentNullException>(() => DestinationCircuit.ReleaseDelays(1, null!, new Random(1)));
        Should.Throw<ArgumentNullException>(() => DestinationCircuit.ReleaseDelays(1, Options, null!));
    }

    [Fact]
    public void The_defaults_are_valid_and_every_bad_setting_is_named()
    {
        new CircuitOptions().Validate("C").ShouldBeEmpty();
        new CircuitOptions { FailureThreshold = 0, Window = TimeSpan.Zero, OpenDuration = TimeSpan.Zero, ReleaseJitter = TimeSpan.FromSeconds(-1) }
            .Validate("C").ShouldBe(
            [
                "C:FailureThreshold must be at least 1.",
                "C:Window must be greater than zero.",
                "C:OpenDuration must be greater than zero.",
                "C:ReleaseJitter must be greater than zero.",
            ]);
    }

    private static DestinationHealth Opened() =>
        DestinationHealth.New("d", Now) with { State = CircuitState.Open, Generation = 1, OpenUntil = Now.AddSeconds(30) };
}
