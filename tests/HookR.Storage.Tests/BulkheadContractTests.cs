using System.Collections.Concurrent;
using HookR.Core.Delivery;
using HookR.Core.Storage;
using Shouldly;

namespace HookR.Storage.Tests;

/// <summary>The claim-time concurrency cap per destination (card M4-05), against both providers.</summary>
public abstract partial class StorageContractTests
{
    /// <summary>A destination's leased rows, read past row-level security.</summary>
    protected abstract Task<int> CountLeasedAsync(string tenantId, params Guid[] subscriptionIds);

    /// <summary>Locks a destination's health row from another connection until the result is disposed.</summary>
    protected abstract Task<IAsyncDisposable> HoldDestinationLockAsync(string tenantId, string destinationKey);

    /// <summary>Changes a destination's deliveries in a transaction that stays open until disposed, as a claim does.</summary>
    protected abstract Task<IAsyncDisposable> HoldDeliveriesLockAsync(string tenantId, Guid subscriptionId);

    /// <summary>Sets a destination's own cap on its existing health row.</summary>
    protected abstract Task SetMaxConcurrencyAsync(string tenantId, string destinationKey, int? maxConcurrency);

    [Fact]
    public async Task A_claim_never_waits_for_a_delivery_of_another_destination()
    {
        // The other claim may be waiting for this destination while it holds those rows.
        var (tenant, eventId) = await SeedAsync(deliveries: 2);
        var rows = await ReadOutboxRowsAsync(tenant, eventId);
        foreach (var (claimed, held) in new[] { (rows[0], rows[1]), (rows[1], rows[0]) })
        {
            await using var claim = await HoldDeliveriesLockAsync(tenant, held.SubscriptionId);

            var store = CreateOutboxStore(tenant);
            (await store.ClaimAsync(2, LongLease, 1, Ct).WaitAsync(Patience, Ct)).ShouldHaveSingleItem().Id.ShouldBe(claimed.Id);
            (await store.ClaimAsync(2, LongLease, 1, Ct).WaitAsync(Patience, Ct)).ShouldBeEmpty("the destination is at its cap");
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Three_dispatchers_against_a_cap_of_two_never_hold_more_than_two_leases_for_one_destination(int subscriptionCount)
    {
        var tenant = NewTenant();
        var seeded = new List<(Guid Subscription, IReadOnlyList<Guid> EventIds)>();
        for (var i = 0; i < subscriptionCount; i++)
        {
            seeded.Add(await SeedSharedAsync(tenant, Orders, 100 / subscriptionCount));
        }

        var subscriptions = seeded.Select(s => s.Subscription).ToArray();
        var sink = new SlowSink();
        var options = new DispatcherOptions { BatchSize = 10, Lease = LongLease, AttemptTimeout = TimeSpan.FromSeconds(30), MaxConcurrencyPerDestination = 2 };
        var dispatchers = Enumerable.Range(0, 3).Select(_ => new Dispatcher(CreateOutboxStore(tenant), sink, options, TimeProvider.System)).ToArray();
        using var done = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        done.CancelAfter(TimeSpan.FromMinutes(2));

        var samples = new List<int>();
        var sampler = Task.Run(async () =>
        {
            while (sink.Delivered.Count < 100 && !done.IsCancellationRequested)
            {
                samples.Add(await CountLeasedAsync(tenant, subscriptions));
                await Task.Delay(2, CancellationToken.None);
            }
        }, Ct);
        var claimsPerDispatcher = await Task.WhenAll(dispatchers.Select(async dispatcher =>
        {
            var claims = 0;
            while (sink.Delivered.Count < 100)
            {
                done.Token.ThrowIfCancellationRequested();
                var pass = await dispatcher.RunOnceAsync(done.Token);
                claims += pass.Claimed;
                if (pass.Claimed == 0)
                {
                    await Task.Delay(5, done.Token);
                }
            }

            return claims;
        }));
        await sampler;

        sink.Delivered.Count.ShouldBe(100);
        sink.MaxInFlight.ShouldBeLessThanOrEqualTo(2);
        samples.Count.ShouldBeGreaterThan(10, "the leases were sampled throughout the run");
        samples.Max().ShouldBeLessThanOrEqualTo(2);
        claimsPerDispatcher.Sum().ShouldBe(100);
        (await ReadRowsAsync(tenant, seeded.SelectMany(s => s.EventIds))).ShouldAllBe(r => r.State == DeliveryState.Delivered && r.AttemptCount == 1);
    }

    [Fact]
    public async Task A_claim_takes_the_cap_minus_the_unexpired_leases()
    {
        var tenant = NewTenant();
        var (subscription, _) = await SeedDestinationAsync(tenant, 3);
        var store = CreateOutboxStore(tenant);

        var first = await store.ClaimAsync(10, LongLease, 2, Ct);
        first.Count.ShouldBe(2);
        (await store.ClaimAsync(10, LongLease, 2, Ct)).ShouldBeEmpty("both slots hold unexpired leases");

        (await store.CompleteAsync(first[0].Id, first[0].ClaimToken!.Value, Delivered, Ct)).ShouldBeTrue();
        (await store.ClaimAsync(10, LongLease, 2, Ct)).ShouldHaveSingleItem().SubscriptionId.ShouldBe(subscription);
        (await CountLeasedAsync(tenant, subscription)).ShouldBe(2);
    }

    [Fact]
    public async Task An_expired_lease_frees_its_slot()
    {
        var tenant = NewTenant();
        await SeedDestinationAsync(tenant, 2);
        var store = CreateOutboxStore(tenant);

        var first = (await store.ClaimAsync(10, TimeSpan.FromMilliseconds(300), 1, Ct)).ShouldHaveSingleItem();
        await Task.Delay(TimeSpan.FromSeconds(1), Ct); // the lease ends on the database clock

        var next = (await store.ClaimAsync(10, LongLease, 1, Ct)).ShouldHaveSingleItem();
        next.Id.ShouldBe(first.Id, "the expired row is due again and earliest");
    }

    [Fact]
    public async Task A_destinations_own_cap_overrides_the_default()
    {
        var tenant = NewTenant();
        await SeedDestinationAsync(tenant, 5);
        await SeedDestinationAsync(tenant, 5);
        var store = CreateOutboxStore(tenant);

        // The first claim creates the earliest destination's health row; its own cap is then raised to 3.
        var first = (await store.ClaimAsync(1, LongLease, 1, Ct)).ShouldHaveSingleItem();
        (await store.CompleteAsync(first.Id, first.ClaimToken!.Value, Delivered, Ct)).ShouldBeTrue();
        await SetMaxConcurrencyAsync(tenant, DestinationCircuit.KeyFor(first.SubscriptionId), 3);

        var claims = await store.ClaimAsync(20, LongLease, 1, Ct);

        claims.Count(c => c.SubscriptionId == first.SubscriptionId).ShouldBe(3);
        claims.Count(c => c.SubscriptionId != first.SubscriptionId).ShouldBe(1, "the other destination keeps the default cap");
    }

    [Fact]
    public async Task A_claim_waits_for_a_destination_another_transaction_holds_then_claims_it()
    {
        var tenant = NewTenant();
        var (held, _) = await SeedDestinationAsync(tenant, 2);
        var store = CreateOutboxStore(tenant);
        var first = (await store.ClaimAsync(10, LongLease, 1, Ct)).ShouldHaveSingleItem("a cap of one");

        Task<IReadOnlyList<OutboxDelivery>> claim;
        await using (await HoldDestinationLockAsync(tenant, DestinationCircuit.KeyFor(held)))
        {
            claim = store.ClaimAsync(10, LongLease, 2, Ct);
            await Task.Delay(TimeSpan.FromMilliseconds(500), Ct);
            claim.IsCompleted.ShouldBeFalse("the claim waits for the destination's lock instead of skipping it");
        }

        var second = (await claim).ShouldHaveSingleItem("the cap of two now leaves one slot");
        second.SubscriptionId.ShouldBe(held);
        second.Id.ShouldNotBe(first.Id);
    }

    [Fact]
    public async Task Three_dispatchers_with_a_failing_destination_whose_circuit_opens_and_probes_never_deadlock()
    {
        var tenant = NewTenant();
        var (failing, _) = await SeedDestinationAsync(tenant, 20);
        var healthy = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            healthy.Add((await SeedDestinationAsync(tenant, 15)).Subscription);
        }

        var sink = new FailingSink(failing);
        var options = new DispatcherOptions
        {
            BatchSize = 8,
            Lease = LongLease,
            AttemptTimeout = TimeSpan.FromSeconds(30),
            MaxConcurrencyPerDestination = 2,
            Retry = new RetryPolicy { BaseDelay = TimeSpan.FromMilliseconds(20), MaxDelay = TimeSpan.FromMilliseconds(50) },
            Circuit = new CircuitOptions { FailureThreshold = 2, OpenDuration = TimeSpan.FromMilliseconds(100), ReleaseJitter = TimeSpan.FromMilliseconds(50) },
        };
        var dispatchers = Enumerable.Range(0, 3).Select(_ => new Dispatcher(CreateOutboxStore(tenant), sink, options, TimeProvider.System)).ToArray();
        using var done = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        done.CancelAfter(TimeSpan.FromMinutes(2));

        // Any deadlock surfaces as an exception from a claim, a completion, or a report.
        await Task.WhenAll(dispatchers.Select(async dispatcher =>
        {
            while (sink.Delivered.Count < 60 || sink.FailedAttempts < 10)
            {
                done.Token.ThrowIfCancellationRequested();
                if ((await dispatcher.RunOnceAsync(done.Token)).Claimed == 0)
                {
                    await Task.Delay(5, done.Token);
                }
            }
        }));

        sink.Delivered.Count.ShouldBe(60, "every healthy destination's rows were delivered");
        (await ReadDestinationHealthAsync(tenant, DestinationCircuit.KeyFor(failing))).ShouldNotBeNull().Generation
            .ShouldBeGreaterThan(2, "the failing destination's circuit opened, was probed, and reopened");
    }

    /// <summary>Fails every attempt for one destination and succeeds the rest.</summary>
    private sealed class FailingSink(Guid failing) : IDeliverySink
    {
        private int _failedAttempts;

        public ConcurrentDictionary<Guid, byte> Delivered { get; } = new();

        public int FailedAttempts => _failedAttempts;

        public async Task<DeliveryAttemptResult> DeliverAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
        {
            await Task.Delay(2, CancellationToken.None);
            if (delivery.SubscriptionId == failing)
            {
                Interlocked.Increment(ref _failedAttempts);
                return DeliveryAttemptResult.Failure("http_503");
            }

            Delivered.TryAdd(delivery.Id, 0);
            return DeliveryAttemptResult.Success;
        }
    }

    /// <summary>Holds each attempt briefly and records the most attempts in flight at once.</summary>
    private sealed class SlowSink : IDeliverySink
    {
        private int _inFlight;
        private int _maxInFlight;

        public ConcurrentDictionary<Guid, byte> Delivered { get; } = new();

        public int MaxInFlight => _maxInFlight;

        public async Task<DeliveryAttemptResult> DeliverAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _inFlight);
            int seen;
            while (now > (seen = _maxInFlight) && Interlocked.CompareExchange(ref _maxInFlight, now, seen) != seen)
            {
            }

            await Task.Delay(10, CancellationToken.None);
            Interlocked.Decrement(ref _inFlight);
            Delivered.TryAdd(delivery.Id, 0);
            return DeliveryAttemptResult.Success;
        }
    }
}
