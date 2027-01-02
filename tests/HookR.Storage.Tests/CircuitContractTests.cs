using HookR.Core.Delivery;
using HookR.Core.Storage;
using Shouldly;

namespace HookR.Storage.Tests;

/// <summary>
/// The destination circuit breaker (card M4-04), against both providers. In M4 each subscription is its own
/// destination. Every test seeds its own tenant.
/// </summary>
public abstract partial class StorageContractTests
{
    private const int ReleaseSeed = 20261215;

    private static readonly DeliveryOutcome RetryNow = new(DeliveryState.Retrying, TimeSpan.Zero, "http_503");

    /// <summary>A destination's circuit, read past row-level security; null when it has no row.</summary>
    protected abstract Task<DestinationHealth?> ReadDestinationHealthAsync(string tenantId, string destinationKey);

    /// <summary>Moves a circuit's open time and probe lease an hour into the past, as if it had waited them out.</summary>
    protected abstract Task ExpireCircuitWaitAsync(string tenantId, string destinationKey);

    [Fact]
    public async Task After_the_threshold_the_circuit_opens_and_no_row_for_the_destination_is_claimed()
    {
        var tenant = NewTenant();
        var (subscription, eventIds) = await SeedDestinationAsync(tenant, 5);
        var (other, otherEvents) = await SeedDestinationAsync(tenant, 1);
        var store = CreateOutboxStore(tenant);
        var options = new CircuitOptions { FailureThreshold = 3 };

        var claims = await store.ClaimAsync(10, LongLease, NoCap, Ct);
        claims.Count.ShouldBe(6);
        claims.ShouldAllBe(c => c.CircuitGeneration == 0, "no destination has a health row yet");
        foreach (var claim in claims.Where(c => c.SubscriptionId == subscription))
        {
            (await store.CompleteAsync(claim.Id, claim.ClaimToken!.Value, RetryNow, Ct)).ShouldBeTrue();
            await store.ReportOutcomeAsync(new CircuitReport(DestinationCircuit.KeyFor(subscription), claim.CircuitGeneration, false), options, new Random(1), Ct);
        }

        var otherClaim = claims.Single(c => c.SubscriptionId == other);
        (await store.CompleteAsync(otherClaim.Id, otherClaim.ClaimToken!.Value, RetryNow, Ct)).ShouldBeTrue();
        (await store.ReportOutcomeAsync(new CircuitReport(DestinationCircuit.KeyFor(other), 0, false), options, new Random(1), Ct)).State.ShouldBe(CircuitState.Closed);

        var health = (await ReadDestinationHealthAsync(tenant, DestinationCircuit.KeyFor(subscription))).ShouldNotBeNull();
        health.State.ShouldBe(CircuitState.Open);
        health.Generation.ShouldBe(1, "the fourth and fifth reports carried generation 0 and did not count");
        health.OpenUntil.ShouldNotBeNull();

        var next = (await store.ClaimAsync(10, LongLease, NoCap, Ct)).ShouldHaveSingleItem("only the closed destination's row is claimed");
        next.SubscriptionId.ShouldBe(other);
        next.CircuitGeneration.ShouldBe(0);
        var rows = await ReadRowsAsync(tenant, eventIds);
        rows.ShouldAllBe(r => r.State == DeliveryState.Retrying && r.AttemptCount == 1, "an open circuit spends no attempts");
        (await ReadRowsAsync(tenant, otherEvents)).ShouldHaveSingleItem().AttemptCount.ShouldBe(2);
    }

    [Fact]
    public async Task With_three_dispatchers_at_half_open_exactly_one_probe_is_claimed()
    {
        var tenant = NewTenant();
        var (subscription, _) = await OpenCircuitAsync(tenant, 5);
        var key = DestinationCircuit.KeyFor(subscription);
        await ExpireCircuitWaitAsync(tenant, key);
        var dispatchers = Enumerable.Range(0, 3).Select(_ => CreateOutboxStore(tenant)).ToArray();

        var claims = (await Task.WhenAll(dispatchers.Select(store => store.ClaimAsync(10, LongLease, NoCap, Ct)))).SelectMany(c => c).ToList();

        var probe = claims.ShouldHaveSingleItem();
        probe.SubscriptionId.ShouldBe(subscription);
        probe.AttemptCount.ShouldBe(2);
        probe.CircuitGeneration.ShouldBe(2, "taking the probe is a state change");
        var health = (await ReadDestinationHealthAsync(tenant, key)).ShouldNotBeNull();
        health.State.ShouldBe(CircuitState.HalfOpen);
        health.Generation.ShouldBe(2);
        health.ProbeLeaseExpiresAt.ShouldNotBeNull();
        (await dispatchers[0].ClaimAsync(10, LongLease, NoCap, Ct)).ShouldBeEmpty("the probe lease is live");
    }

    [Fact]
    public async Task A_late_report_from_the_previous_generation_neither_reopens_nor_closes_the_circuit()
    {
        var tenant = NewTenant();
        var (subscription, _) = await OpenCircuitAsync(tenant, 2);
        var key = DestinationCircuit.KeyFor(subscription);
        await ExpireCircuitWaitAsync(tenant, key);
        var store = CreateOutboxStore(tenant);
        var probe = (await store.ClaimAsync(10, LongLease, NoCap, Ct)).ShouldHaveSingleItem();
        var options = new CircuitOptions { FailureThreshold = 1 };
        var halfOpen = (await ReadDestinationHealthAsync(tenant, key)).ShouldNotBeNull();

        var lateFailure = await store.ReportOutcomeAsync(new CircuitReport(DestinationCircuit.KeyFor(subscription), 0, false), options, new Random(1), Ct);
        var lateSuccess = await store.ReportOutcomeAsync(new CircuitReport(DestinationCircuit.KeyFor(subscription), 0, true), options, new Random(1), Ct);

        lateFailure.ShouldBe(halfOpen);
        lateSuccess.ShouldBe(halfOpen);
        (await ReadDestinationHealthAsync(tenant, key)).ShouldBe(halfOpen);

        (await store.CompleteAsync(probe.Id, probe.ClaimToken!.Value, RetryNow, Ct)).ShouldBeTrue();
        var reopened = await store.ReportOutcomeAsync(new CircuitReport(DestinationCircuit.KeyFor(subscription), probe.CircuitGeneration, false), options, new Random(1), Ct);
        reopened.State.ShouldBe(CircuitState.Open, "the probe's own failure reopens it");
        reopened.Generation.ShouldBe(3);
    }

    [Fact]
    public async Task Rows_released_when_the_circuit_closes_get_spread_next_attempt_times()
    {
        var tenant = NewTenant();
        var (subscription, eventIds) = await OpenCircuitAsync(tenant, 21);
        var key = DestinationCircuit.KeyFor(subscription);
        await ExpireCircuitWaitAsync(tenant, key);
        var store = CreateOutboxStore(tenant);
        var options = new CircuitOptions { FailureThreshold = 1, ReleaseJitter = TimeSpan.FromMinutes(10) };

        var probe = (await store.ClaimAsync(1, LongLease, NoCap, Ct)).ShouldHaveSingleItem();
        (await store.CompleteAsync(probe.Id, probe.ClaimToken!.Value, Delivered, Ct)).ShouldBeTrue();
        var closed = await store.ReportOutcomeAsync(new CircuitReport(DestinationCircuit.KeyFor(subscription), probe.CircuitGeneration, true), options, new Random(ReleaseSeed), Ct);

        closed.State.ShouldBe(CircuitState.Closed);
        closed.Generation.ShouldBe(3);
        var released = (await ReadRowsAsync(tenant, eventIds)).Where(r => r.Id != probe.Id).ToList();
        released.Count.ShouldBe(20);
        released.Select(r => r.NextAttemptAt).Distinct().Count().ShouldBe(20, "no two released rows share a next attempt time");
        released.ShouldAllBe(r => r.NextAttemptAt > probe.NextAttemptAt && r.NextAttemptAt <= probe.LeaseExpiresAt!.Value + options.ReleaseJitter);
        (await store.ClaimAsync(30, LongLease, NoCap, Ct)).ShouldBeEmpty("the released rows wait out their jitter");
    }

    [Fact]
    public async Task Closing_a_circuit_never_waits_for_a_delivery_of_another_destination()
    {
        var tenant = NewTenant();
        var (subscription, _) = await OpenCircuitAsync(tenant, 3);
        await ExpireCircuitWaitAsync(tenant, DestinationCircuit.KeyFor(subscription));
        var store = CreateOutboxStore(tenant);
        var probe = (await store.ClaimAsync(1, LongLease, NoCap, Ct)).ShouldHaveSingleItem();
        (await store.CompleteAsync(probe.Id, probe.ClaimToken!.Value, Delivered, Ct)).ShouldBeTrue();
        var (other, _) = await SeedDestinationAsync(tenant, 3);
        await using var claim = await HoldDeliveriesLockAsync(tenant, other);

        var closed = await store.ReportOutcomeAsync(new CircuitReport(DestinationCircuit.KeyFor(subscription), probe.CircuitGeneration, true), new CircuitOptions(), new Random(1), Ct)
            .WaitAsync(Patience, Ct);

        closed.State.ShouldBe(CircuitState.Closed);
    }

    [Fact]
    public async Task An_open_circuit_past_its_wait_takes_no_probe_while_its_subscription_is_paused()
    {
        var tenant = NewTenant();
        var (subscription, eventIds) = await OpenCircuitAsync(tenant, 2);
        var key = DestinationCircuit.KeyFor(subscription);
        await ExpireCircuitWaitAsync(tenant, key);
        await ChangeSubscriptionAsync(tenant, subscription, s => s with { Paused = true });
        var before = (await ReadDestinationHealthAsync(tenant, key)).ShouldNotBeNull();
        var store = CreateOutboxStore(tenant);

        (await store.ClaimAsync(10, LongLease, NoCap, Ct)).ShouldBeEmpty();
        (await ReadDestinationHealthAsync(tenant, key)).ShouldBe(before, "the circuit still waits for a probe");
        (await ReadRowsAsync(tenant, eventIds)).ShouldAllBe(r => r.AttemptCount == 1);

        await ChangeSubscriptionAsync(tenant, subscription, s => s with { Paused = false });
        (await store.ClaimAsync(10, LongLease, NoCap, Ct)).ShouldHaveSingleItem("the probe");
        (await ReadDestinationHealthAsync(tenant, key)).ShouldNotBeNull().State.ShouldBe(CircuitState.HalfOpen);
    }

    [Fact]
    public async Task Report_rejects_missing_arguments()
    {
        var store = CreateOutboxStore(NewTenant());
        var report = new CircuitReport("any", 0, true);

        await Should.ThrowAsync<ArgumentNullException>(() => store.ReportOutcomeAsync(null!, new CircuitOptions(), new Random(1), Ct));
        await Should.ThrowAsync<ArgumentNullException>(() => store.ReportOutcomeAsync(report, null!, new Random(1), Ct));
        await Should.ThrowAsync<ArgumentNullException>(() => store.ReportOutcomeAsync(report, new CircuitOptions(), null!, Ct));
    }

    // Seeds the rows, fails the first attempt with a threshold of one, and completes the rest as due retries, so the
    // circuit is open (generation 1) with every row due.
    private async Task<(Guid Subscription, IReadOnlyList<Guid> EventIds)> OpenCircuitAsync(string tenant, int rows)
    {
        var seeded = await SeedDestinationAsync(tenant, rows);
        var store = CreateOutboxStore(tenant);
        var options = new CircuitOptions { FailureThreshold = 1 };
        foreach (var claim in await store.ClaimAsync(rows, LongLease, NoCap, Ct))
        {
            (await store.CompleteAsync(claim.Id, claim.ClaimToken!.Value, RetryNow, Ct)).ShouldBeTrue();
            await store.ReportOutcomeAsync(new CircuitReport(DestinationCircuit.KeyFor(seeded.Subscription), claim.CircuitGeneration, false), options, new Random(1), Ct);
        }

        (await ReadDestinationHealthAsync(tenant, DestinationCircuit.KeyFor(seeded.Subscription))).ShouldNotBeNull().State.ShouldBe(CircuitState.Open);
        return seeded;
    }

    private async Task<(Guid Subscription, IReadOnlyList<Guid> EventIds)> SeedDestinationAsync(string tenant, int rows)
    {
        var subscription = (await NewSubscriptionsAsync(tenant, 1)).Single();
        var inbox = CreateInboxStoreFor(tenant);
        var eventIds = new List<Guid>();
        for (var i = 0; i < rows; i++)
        {
            var inboxEvent = NewEvent();
            (await inbox.AcceptAsync(inboxEvent, [subscription], Ct)).ShouldBe(AcceptResult.Accepted);
            eventIds.Add(inboxEvent.Id);
        }

        return (subscription, eventIds);
    }

    private async Task<IReadOnlyList<OutboxDelivery>> ReadRowsAsync(string tenant, IEnumerable<Guid> eventIds)
    {
        var rows = new List<OutboxDelivery>();
        foreach (var eventId in eventIds)
        {
            rows.AddRange(await ReadOutboxRowsAsync(tenant, eventId));
        }

        return rows;
    }
}
