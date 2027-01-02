using System.Diagnostics;
using HookR.Core.Delivery;
using HookR.Core.Storage;
using Shouldly;

namespace HookR.Storage.Tests;

/// <summary>
/// The maximum-age sweep (card P-08), against both providers. Every time is written to the database relative to its own
/// clock, so no test waits for a row to age. Every test seeds its own tenant.
/// </summary>
public abstract partial class StorageContractTests
{
    private const int HourInSeconds = 3600;
    private const int SweepBatch = 500;

    /// <summary>A sweep store acting as <paramref name="tenantId"/>.</summary>
    protected abstract IOutboxSweepStore CreateSweepStore(string tenantId);

    /// <summary>Sets when one row was created and last requeued, on the database clock and past row-level security.</summary>
    protected abstract Task SetAgeAsync(string tenantId, Guid deliveryId, int createdSecondsAgo, int? requeuedSecondsAgo);

    [Fact]
    public Task Behind_an_open_circuit_only_the_row_past_its_maximum_age_dead_letters() => WithinOneSecondAsync(async () =>
    {
        var tenant = NewTenant();
        var (subscription, eventIds) = await OpenCircuitAsync(tenant, 2);
        await ChangeSubscriptionAsync(tenant, subscription, s => s with { MaxAge = TimeSpan.FromHours(1) });
        var rows = await ReadRowsAsync(tenant, eventIds);
        var key = DestinationCircuit.KeyFor(subscription);
        var circuit = (await ReadDestinationHealthAsync(tenant, key)).ShouldNotBeNull();
        var timer = Stopwatch.StartNew();
        await SetAgeAsync(tenant, rows[0].Id, HourInSeconds + 1, null);
        await SetAgeAsync(tenant, rows[1].Id, HourInSeconds - 1, null);

        var result = await CreateSweepStore(tenant).SweepAsync(SweepBatch, Ct);

        return (timer.Elapsed, async () =>
        {
            result.ShouldBe(new SweepResult(1, 0));
            var after = (await ReadRowsAsync(tenant, eventIds)).ToDictionary(r => r.Id);
            after[rows[0].Id].State.ShouldBe(DeliveryState.DeadLettered);
            after[rows[0].Id].LastErrorCode.ShouldBe(Dispatcher.MaxAgeErrorCode);
            after[rows[1].Id].State.ShouldBe(DeliveryState.Retrying);
            after[rows[1].Id].LastErrorCode.ShouldBe(rows[1].LastErrorCode);
            after.Values.ShouldAllBe(r => r.AttemptCount == 1, "a sweep makes no attempt");
            (await ReadDestinationHealthAsync(tenant, key)).ShouldBe(circuit);
        });
    });

    [Fact]
    public Task Of_a_paused_subscription_only_the_row_past_its_maximum_age_dead_letters() => WithinOneSecondAsync(async () =>
    {
        var tenant = NewTenant();
        var (subscription, eventIds) = await SeedDestinationAsync(tenant, 2);
        await ChangeSubscriptionAsync(tenant, subscription, s => s with { Paused = true, MaxAge = TimeSpan.FromHours(1) });
        var rows = await ReadRowsAsync(tenant, eventIds);
        var timer = Stopwatch.StartNew();
        await SetAgeAsync(tenant, rows[0].Id, HourInSeconds + 1, null);
        await SetAgeAsync(tenant, rows[1].Id, HourInSeconds - 1, null);

        var result = await CreateSweepStore(tenant).SweepAsync(SweepBatch, Ct);

        return (timer.Elapsed, async () =>
        {
            result.ShouldBe(new SweepResult(1, 0));
            var after = (await ReadRowsAsync(tenant, eventIds)).ToDictionary(r => r.Id);
            after[rows[0].Id].State.ShouldBe(DeliveryState.DeadLettered);
            after[rows[0].Id].LastErrorCode.ShouldBe(Dispatcher.MaxAgeErrorCode);
            after[rows[1].Id].State.ShouldBe(DeliveryState.Pending);
            after.Values.ShouldAllBe(r => r.AttemptCount == 0);
        });
    });

    [Fact]
    public async Task A_requeued_rows_age_counts_from_the_requeue_not_its_creation()
    {
        var tenant = NewTenant();
        var (subscription, eventIds) = await SeedDestinationAsync(tenant, 2);
        await ChangeSubscriptionAsync(tenant, subscription, s => s with { MaxAge = TimeSpan.FromHours(1) });
        var rows = await ReadRowsAsync(tenant, eventIds);
        await SetAgeAsync(tenant, rows[0].Id, 72 * HourInSeconds, HourInSeconds / 2);
        await SetAgeAsync(tenant, rows[1].Id, 72 * HourInSeconds, 2 * HourInSeconds);

        (await CreateSweepStore(tenant).SweepAsync(SweepBatch, Ct)).ShouldBe(new SweepResult(1, 0));

        var after = (await ReadRowsAsync(tenant, eventIds)).ToDictionary(r => r.Id);
        after[rows[0].Id].State.ShouldBe(DeliveryState.Pending);
        after[rows[1].Id].State.ShouldBe(DeliveryState.DeadLettered);
    }

    [Fact]
    public async Task Each_subscriptions_own_maximum_age_applies_even_a_very_long_one()
    {
        var tenant = NewTenant();
        var (brief, briefEvents) = await SeedDestinationAsync(tenant, 1);
        var (patient, patientEvents) = await SeedDestinationAsync(tenant, 1);
        await ChangeSubscriptionAsync(tenant, brief, s => s with { MaxAge = TimeSpan.FromDays(40) });
        await ChangeSubscriptionAsync(tenant, patient, s => s with { MaxAge = TimeSpan.FromDays(36_500) });
        foreach (var row in await ReadRowsAsync(tenant, briefEvents.Concat(patientEvents)))
        {
            await SetAgeAsync(tenant, row.Id, 41 * 24 * HourInSeconds, null);
        }

        (await CreateSweepStore(tenant).SweepAsync(SweepBatch, Ct)).ShouldBe(new SweepResult(1, 0));

        (await ReadRowsAsync(tenant, briefEvents)).Single().State.ShouldBe(DeliveryState.DeadLettered);
        (await ReadRowsAsync(tenant, patientEvents)).Single().State.ShouldBe(DeliveryState.Pending);
    }

    [Fact]
    public async Task Waiting_rows_of_a_deleted_subscription_are_cancelled_whatever_their_age()
    {
        var tenant = NewTenant();
        var subscription = (await NewSubscriptionsAsync(tenant, 1)).Single();
        (await CreateSubscriptionStore(tenant).DeleteAsync(subscription, Ct)).ShouldBeTrue();

        // As when ingest read the subscription just before the delete and wrote its rows just after.
        InboxEvent[] events = [NewEvent(), NewEvent()];
        foreach (var inboxEvent in events)
        {
            (await CreateInboxStoreFor(tenant).AcceptAsync(inboxEvent, [subscription], Ct)).ShouldBe(AcceptResult.Accepted);
        }

        var old = (await ReadOutboxRowsAsync(tenant, events[0].Id)).Single();
        await SetAgeAsync(tenant, old.Id, 72 * HourInSeconds, null);

        (await CreateSweepStore(tenant).SweepAsync(SweepBatch, Ct)).ShouldBe(new SweepResult(0, 2));

        var rows = await ReadRowsAsync(tenant, events.Select(e => e.Id));
        rows.ShouldAllBe(r => r.State == DeliveryState.Cancelled && r.LastErrorCode == null && r.AttemptCount == 0);
    }

    [Fact]
    public async Task Leased_and_finished_rows_and_another_tenants_rows_are_never_swept()
    {
        var tenant = NewTenant();
        DeliveryState[] states = [DeliveryState.Leased, DeliveryState.Delivered, DeliveryState.DeadLettered, DeliveryState.Cancelled, DeliveryState.Erased];
        var (_, eventIds) = await SeedDestinationAsync(tenant, states.Length);
        var rows = await ReadRowsAsync(tenant, eventIds);
        for (var i = 0; i < states.Length; i++)
        {
            await SetDeliveryAsync(tenant, rows[i].Id, states[i], attemptCount: 1);
            await SetAgeAsync(tenant, rows[i].Id, 72 * HourInSeconds, null);
        }

        var otherTenant = NewTenant();
        var (_, otherEvents) = await SeedDestinationAsync(otherTenant, 1);
        var other = (await ReadRowsAsync(otherTenant, otherEvents)).Single();
        await SetAgeAsync(otherTenant, other.Id, 72 * HourInSeconds, null);

        (await CreateSweepStore(tenant).SweepAsync(SweepBatch, Ct)).ShouldBe(new SweepResult(0, 0));

        var after = (await ReadRowsAsync(tenant, eventIds)).ToDictionary(r => r.Id);
        for (var i = 0; i < states.Length; i++)
        {
            after[rows[i].Id].State.ShouldBe(states[i]);
            after[rows[i].Id].LastErrorCode.ShouldBeNull();
        }

        (await ReadRowsAsync(otherTenant, otherEvents)).Single().State.ShouldBe(DeliveryState.Pending);
    }

    [Fact]
    public async Task A_sweep_ends_at_most_the_count_asked_for_and_the_next_one_goes_on()
    {
        var tenant = NewTenant();
        var (_, eventIds) = await SeedDestinationAsync(tenant, 5);
        foreach (var row in await ReadRowsAsync(tenant, eventIds))
        {
            await SetAgeAsync(tenant, row.Id, 72 * HourInSeconds, null);
        }

        var store = CreateSweepStore(tenant);
        (await store.SweepAsync(3, Ct)).ShouldBe(new SweepResult(3, 0));
        (await store.SweepAsync(3, Ct)).ShouldBe(new SweepResult(2, 0));
        (await store.SweepAsync(3, Ct)).Total.ShouldBe(0);
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => store.SweepAsync(0, Ct));
    }

    [Fact]
    public async Task Two_sweeps_beside_a_dispatcher_never_deadlock_or_move_a_row_twice()
    {
        var tenant = NewTenant();
        var (paused, pausedEvents) = await SeedDestinationAsync(tenant, 60);
        var (active, freshEvents) = await SeedDestinationAsync(tenant, 40);
        var (_, contestedEvents) = await SeedDestinationAsync(tenant, 40);
        await ChangeSubscriptionAsync(tenant, paused, s => s with { Paused = true });
        foreach (var row in await ReadRowsAsync(tenant, pausedEvents.Concat(contestedEvents)))
        {
            await SetAgeAsync(tenant, row.Id, 72 * HourInSeconds, null);
        }

        // Only the sweeps can end the paused rows. The dispatcher and the sweeps race for the contested ones, and both
        // end a row past its age the same way.
        var sink = new RecordingSink();
        var options = new DispatcherOptions { BatchSize = 7 };
        var dispatcher = new Dispatcher(CreateOutboxStore(tenant), sink, options, TimeProvider.System);
        var claimed = 0;
        var dispatching = Task.Run(
            async () =>
            {
                int pass;
                do
                {
                    pass = (await dispatcher.RunOnceAsync(Ct)).Claimed;
                    claimed += pass;
                }
                while (pass > 0);
            },
            Ct);
        var sweeping = Enumerable.Range(0, 2).Select(async _ =>
        {
            var store = CreateSweepStore(tenant);
            var swept = 0;
            for (var pass = 0; pass < 60; pass++)
            {
                swept += (await store.SweepAsync(5, Ct)).Total;
            }

            return swept;
        }).ToArray();

        // A deadlock reaches the caller as an exception.
        await dispatching;
        var sweptTotal = (await Task.WhenAll(sweeping)).Sum();
        sweptTotal += (await CreateSweepStore(tenant).SweepAsync(SweepBatch, Ct)).Total;

        (sweptTotal + claimed).ShouldBe(140, "every row was ended once, by a sweep or by the dispatcher");
        (await ReadRowsAsync(tenant, pausedEvents.Concat(contestedEvents)))
            .ShouldAllBe(r => r.State == DeliveryState.DeadLettered && r.LastErrorCode == Dispatcher.MaxAgeErrorCode);
        (await ReadRowsAsync(tenant, freshEvents)).ShouldAllBe(r => r.State == DeliveryState.Delivered && r.SubscriptionId == active);
        sink.Attempts.Count.ShouldBe(40, "no row past its age was attempted");
    }

    // A row one second under its age passes it while a slow machine is still working. Such a run proves nothing, so it is
    // done again with new rows; the checks run only on a sweep that finished inside the second.
    private static async Task WithinOneSecondAsync(Func<Task<(TimeSpan Elapsed, Func<Task> Check)>> scenario)
    {
        for (var run = 0; run < 10; run++)
        {
            var (elapsed, check) = await scenario();
            if (elapsed < TimeSpan.FromSeconds(1))
            {
                await check();
                return;
            }
        }

        throw new InvalidOperationException("Ten sweeps in a row took longer than a second.");
    }
}
