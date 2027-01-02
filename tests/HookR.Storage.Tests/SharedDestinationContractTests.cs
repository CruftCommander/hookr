using HookR.Core.Delivery;
using HookR.Core.Storage;
using Shouldly;

namespace HookR.Storage.Tests;

/// <summary>
/// Subscriptions that share a destination, and so its circuit and its cap (card P-16), against both providers. Every test
/// seeds its own tenant.
/// </summary>
public abstract partial class StorageContractTests
{
    private const string Orders = "https://orders.example.com/hooks";

    private const string Billing = "https://orders.example.com/billing";

    [Fact]
    public async Task Failures_from_either_subscription_open_the_circuit_for_both_and_one_probe_is_sent()
    {
        var tenant = NewTenant();
        var (first, _) = await SeedSharedAsync(tenant, Orders, 2);
        var (second, _) = await SeedSharedAsync(tenant, Orders, 2);
        var (apart, _) = await SeedSharedAsync(tenant, Billing, 1);
        var store = CreateOutboxStore(tenant);
        var options = new CircuitOptions { FailureThreshold = 2 };
        var claims = await store.ClaimAsync(10, LongLease, NoCap, Ct);
        claims.Count.ShouldBe(5);
        claims.Where(c => c.SubscriptionId != apart).ShouldAllBe(c => c.DestinationKey == Orders);
        claims.Single(c => c.SubscriptionId == apart).DestinationKey.ShouldBe(Billing);

        // One failure from each subscription is enough to reach the threshold of two.
        foreach (var claim in new[] { claims.First(c => c.SubscriptionId == first), claims.First(c => c.SubscriptionId == second) })
        {
            await store.ReportOutcomeAsync(new CircuitReport(claim.DestinationKey, claim.CircuitGeneration, false), options, new Random(1), Ct);
        }

        foreach (var claim in claims)
        {
            (await store.CompleteAsync(claim.Id, claim.ClaimToken!.Value, RetryNow, Ct)).ShouldBeTrue();
        }

        (await ReadDestinationHealthAsync(tenant, Orders)).ShouldNotBeNull().State.ShouldBe(CircuitState.Open);
        var open = (await store.ClaimAsync(10, LongLease, NoCap, Ct)).ShouldHaveSingleItem("another path on the same host stays independent");
        open.SubscriptionId.ShouldBe(apart);

        await ExpireCircuitWaitAsync(tenant, Orders);
        var probes = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => CreateOutboxStore(tenant).ClaimAsync(10, LongLease, NoCap, Ct)));
        var probe = probes.SelectMany(claimed => claimed).ShouldHaveSingleItem("one probe for the destination, not one for each subscription");
        probe.DestinationKey.ShouldBe(Orders);

        (await store.CompleteAsync(probe.Id, probe.ClaimToken!.Value, Delivered, Ct)).ShouldBeTrue();
        var jitter = new CircuitOptions { FailureThreshold = 2, ReleaseJitter = TimeSpan.FromMinutes(10) };
        (await store.ReportOutcomeAsync(new CircuitReport(Orders, probe.CircuitGeneration, true), jitter, new Random(1), Ct)).State.ShouldBe(CircuitState.Closed);
        (await store.ClaimAsync(10, LongLease, NoCap, Ct)).ShouldBeEmpty("the waiting deliveries of both subscriptions are spread out");
    }

    [Fact]
    public async Task A_paused_subscriptions_running_attempts_still_count_toward_the_shared_cap()
    {
        var tenant = NewTenant();
        var (first, _) = await SeedSharedAsync(tenant, Orders, 1);
        var store = CreateOutboxStore(tenant);
        (await store.ClaimAsync(10, LongLease, 1, Ct)).ShouldHaveSingleItem();
        await ChangeSubscriptionAsync(tenant, first, s => s with { Paused = true });
        var (second, _) = await SeedSharedAsync(tenant, Orders, 1);

        (await store.ClaimAsync(10, LongLease, 1, Ct)).ShouldBeEmpty();
        (await store.ClaimAsync(10, LongLease, 2, Ct)).ShouldHaveSingleItem().SubscriptionId.ShouldBe(second);
    }

    [Fact]
    public async Task A_subscription_that_moves_leaves_an_open_circuit_behind()
    {
        var tenant = NewTenant();
        var (subscription, _) = await SeedSharedAsync(tenant, Orders, 2);
        var store = CreateOutboxStore(tenant);
        foreach (var claim in await store.ClaimAsync(10, LongLease, NoCap, Ct))
        {
            (await store.CompleteAsync(claim.Id, claim.ClaimToken!.Value, RetryNow, Ct)).ShouldBeTrue();
            await store.ReportOutcomeAsync(
                new CircuitReport(claim.DestinationKey, claim.CircuitGeneration, false), new CircuitOptions { FailureThreshold = 1 }, new Random(1), Ct);
        }

        (await store.ClaimAsync(10, LongLease, NoCap, Ct)).ShouldBeEmpty();

        await ChangeSubscriptionAsync(tenant, subscription, s => s with { Destination = s.Destination with { Key = Billing } });

        var moved = await store.ClaimAsync(10, LongLease, NoCap, Ct);
        moved.Count.ShouldBe(2);
        moved.ShouldAllBe(c => c.DestinationKey == Billing && c.CircuitGeneration == 0);
    }

    [Fact]
    public async Task Claims_of_destinations_whose_keys_differ_only_in_case_never_deadlock()
    {
        // SQL Server takes the first and the last for one destination, and its B sorts between them by character code.
        var tenant = NewTenant();
        foreach (var path in new[] { "A", "B", "a" })
        {
            await SeedSharedAsync(tenant, "https://orders.example.com/" + path, 20);
        }

        using var done = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        done.CancelAfter(TimeSpan.FromMinutes(2));
        var claimed = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            var store = CreateOutboxStore(tenant);
            var count = 0;
            for (var empty = 0; empty < 3;)
            {
                var claims = await store.ClaimAsync(6, LongLease, NoCap, done.Token);
                count += claims.Count;
                empty = claims.Count == 0 ? empty + 1 : 0;
            }

            return count;
        }));

        claimed.Sum().ShouldBe(60);
    }

    [Fact]
    public async Task A_delete_takes_the_new_destinations_lock_when_the_subscription_moves_while_it_waits()
    {
        var tenant = NewTenant();
        var (subscription, eventIds) = await SeedSharedAsync(tenant, Orders, 1);
        await SeedSharedAsync(tenant, Billing, 1);
        (await CreateOutboxStore(tenant).ClaimAsync(2, LongLease, NoCap, Ct)).Count.ShouldBe(2, "a claim creates both destinations' rows");
        var briefly = TimeSpan.FromMilliseconds(500);

        Task<bool> delete;
        await using (await HoldDestinationLockAsync(tenant, Billing))
        {
            await using (await HoldDestinationLockAsync(tenant, Orders))
            {
                delete = CreateSubscriptionStore(tenant).DeleteAsync(subscription, Ct);
                (await Task.WhenAny(delete, Task.Delay(briefly, Ct))).ShouldNotBe(delete, "the old destination's lock is held");
                await ChangeSubscriptionAsync(tenant, subscription, s => s with { Destination = s.Destination with { Key = Billing } });
            }

            (await Task.WhenAny(delete, Task.Delay(briefly, Ct))).ShouldNotBe(delete, "the new destination's lock is held");
        }

        (await delete.WaitAsync(Patience, Ct)).ShouldBeTrue();
        (await CreateSubscriptionStore(tenant).GetAsync(subscription, Ct)).ShouldBeNull();
        (await ReadRowsAsync(tenant, eventIds)).ShouldHaveSingleItem().State.ShouldBe(DeliveryState.Cancelled);
    }

    [Fact]
    public async Task The_destinations_key_is_stored_and_read_back_and_one_too_long_is_hashed()
    {
        var tenant = NewTenant();
        var store = CreateSubscriptionStore(tenant);
        var longest = NewSubscription();
        longest = longest with { Destination = longest.Destination with { Key = "https://orders.example.com/".PadRight(500, 'x') } };
        var tooLong = NewSubscription();
        tooLong = tooLong with { Destination = tooLong.Destination with { Key = longest.Destination.Key + "x" } };
        await store.CreateAsync(longest, Ct);
        await store.CreateAsync(tooLong, Ct);

        (await ReadSubscriptionRowAsync(longest.Id)).DestinationKey.ShouldBe(longest.Destination.Key);
        (await store.GetAsync(longest.Id, Ct)).ShouldNotBeNull().Destination.Key.ShouldBe(longest.Destination.Key);
        var hashed = (await store.GetAsync(tooLong.Id, Ct)).ShouldNotBeNull();
        hashed.Destination.Key.ShouldBe(DestinationCircuit.KeyFor(tooLong));
        DestinationCircuit.KeyFor(hashed).ShouldBe(hashed.Destination.Key, "saving it again keeps the key");
    }

    /// <summary>A subscription whose destination has this key, with this many deliveries due.</summary>
    private async Task<(Guid Subscription, IReadOnlyList<Guid> EventIds)> SeedSharedAsync(string tenant, string key, int rows)
    {
        var subscription = NewSubscription();
        await CreateSubscriptionStore(tenant).CreateAsync(subscription with { Destination = subscription.Destination with { Key = key } }, Ct);
        var eventIds = new List<Guid>();
        for (var i = 0; i < rows; i++)
        {
            var inboxEvent = NewEvent();
            (await CreateInboxStoreFor(tenant).AcceptAsync(inboxEvent, [subscription.Id], Ct)).ShouldBe(AcceptResult.Accepted);
            eventIds.Add(inboxEvent.Id);
        }

        return (subscription.Id, eventIds);
    }
}
