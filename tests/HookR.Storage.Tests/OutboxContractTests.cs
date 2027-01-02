using System.Collections.Concurrent;
using HookR.Core.Delivery;
using HookR.Core.Routing;
using HookR.Core.Storage;
using Shouldly;

namespace HookR.Storage.Tests;

/// <summary>
/// Leased claims and fencing (card M4-02). Every test seeds its own tenant, so a claim never takes rows another test
/// wrote, and both providers run the same tests.
/// </summary>
public abstract partial class StorageContractTests
{
    private static readonly TimeSpan LongLease = TimeSpan.FromMinutes(5);

    /// <summary>How long a call that must not wait for a lock may take.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    // A cap no test reaches, for tests that are not about the bulkhead.
    private const int NoCap = 1000;

    /// <summary>An inbox store writing as <paramref name="tenantId"/>.</summary>
    protected abstract IInboxStore CreateInboxStoreFor(string tenantId);

    /// <summary>An outbox store claiming as <paramref name="tenantId"/>.</summary>
    protected abstract IOutboxStore CreateOutboxStore(string tenantId);

    /// <summary>The outbox rows of one event, read past row-level security.</summary>
    protected abstract Task<IReadOnlyList<OutboxDelivery>> ReadOutboxRowsAsync(string tenantId, Guid inboxEventId);

    [Fact]
    public async Task Two_dispatchers_over_200_rows_deliver_each_row_exactly_once()
    {
        var (tenant, inboxEventId) = await SeedAsync(200);
        var sink = new RecordingSink();
        var options = new DispatcherOptions { BatchSize = 15, Lease = LongLease, AttemptTimeout = TimeSpan.FromSeconds(30) };
        var dispatchers = new[]
        {
            new Dispatcher(CreateOutboxStore(tenant), sink, options, TimeProvider.System),
            new Dispatcher(CreateOutboxStore(tenant), sink, options, TimeProvider.System),
        };

        var summaries = await Task.WhenAll(dispatchers.Select(async dispatcher =>
        {
            var total = new List<DispatchSummary>();
            DispatchSummary pass;
            do
            {
                pass = await dispatcher.RunOnceAsync(CancellationToken.None);
                total.Add(pass);
            }
            while (pass.Claimed > 0);
            return total;
        }));

        sink.Overlaps.ShouldBe(0, "no row was ever held by two attempts at once");
        sink.Attempts.Count.ShouldBe(200);
        sink.Attempts.Values.ShouldAllBe(count => count == 1);
        summaries.SelectMany(s => s).Sum(s => s.Delivered).ShouldBe(200);
        summaries.SelectMany(s => s).Sum(s => s.LeasesLost).ShouldBe(0);
        summaries.ShouldAllBe(passes => passes.Sum(p => p.Claimed) > 0, "both dispatchers took part");

        var rows = await ReadOutboxRowsAsync(tenant, inboxEventId);
        rows.Count.ShouldBe(200);
        rows.ShouldAllBe(r => r.State == DeliveryState.Delivered && r.AttemptCount == 1 && r.ClaimToken == null && r.LeaseExpiresAt == null);
    }

    [Fact]
    public async Task A_dispatcher_whose_lease_expired_cannot_complete_and_the_newer_claim_keeps_the_row()
    {
        var (tenant, inboxEventId) = await SeedAsync(1);
        var store = CreateOutboxStore(tenant);

        var first = (await store.ClaimAsync(10, TimeSpan.FromMilliseconds(300), NoCap, Ct)).ShouldHaveSingleItem();
        await Task.Delay(TimeSpan.FromSeconds(1), Ct); // the lease ends on the database clock
        var second = (await store.ClaimAsync(10, LongLease, NoCap, Ct)).ShouldHaveSingleItem();

        second.Id.ShouldBe(first.Id);
        second.ClaimToken.ShouldNotBe(first.ClaimToken);
        second.AttemptCount.ShouldBe(2);
        (await store.CompleteAsync(first.Id, first.ClaimToken!.Value, Delivered, Ct)).ShouldBeFalse();

        var row = (await ReadOutboxRowsAsync(tenant, inboxEventId)).ShouldHaveSingleItem();
        row.State.ShouldBe(DeliveryState.Leased);
        row.ClaimToken.ShouldBe(second.ClaimToken);

        (await store.CompleteAsync(second.Id, second.ClaimToken!.Value, Delivered, Ct)).ShouldBeTrue();
        (await ReadOutboxRowsAsync(tenant, inboxEventId)).ShouldHaveSingleItem().State.ShouldBe(DeliveryState.Delivered);
    }

    [Fact]
    public async Task An_expired_lease_cannot_complete_even_before_another_claim()
    {
        var (tenant, inboxEventId) = await SeedAsync(1);
        var store = CreateOutboxStore(tenant);

        var claim = (await store.ClaimAsync(1, TimeSpan.FromMilliseconds(300), NoCap, Ct)).ShouldHaveSingleItem();
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);

        (await store.CompleteAsync(claim.Id, claim.ClaimToken!.Value, Delivered, Ct)).ShouldBeFalse();
        (await ReadOutboxRowsAsync(tenant, inboxEventId)).ShouldHaveSingleItem().State.ShouldBe(DeliveryState.Leased);
    }

    [Fact]
    public async Task A_claim_writes_the_lease_token_and_attempt_and_skips_rows_already_leased()
    {
        var (tenant, _) = await SeedAsync(3);
        var store = CreateOutboxStore(tenant);

        var claimed = await store.ClaimAsync(2, LongLease, NoCap, Ct);
        claimed.Count.ShouldBe(2);
        claimed.ShouldAllBe(d => d.State == DeliveryState.Leased && d.AttemptCount == 1 && d.ClaimToken != null);
        claimed.Select(d => d.ClaimToken).Distinct().Count().ShouldBe(2);
        claimed.ShouldAllBe(d => d.LeaseExpiresAt > d.NextAttemptAt + TimeSpan.FromMinutes(4));

        (await store.ClaimAsync(10, LongLease, NoCap, Ct)).Count.ShouldBe(1, "only the unleased row is left");
        (await store.ClaimAsync(10, LongLease, NoCap, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_retry_waits_until_its_next_attempt_time_and_records_its_error_code()
    {
        var (tenant, inboxEventId) = await SeedAsync(1);
        var store = CreateOutboxStore(tenant);
        var claim = (await store.ClaimAsync(1, LongLease, NoCap, Ct)).ShouldHaveSingleItem();

        (await store.CompleteAsync(claim.Id, claim.ClaimToken!.Value, new DeliveryOutcome(DeliveryState.Retrying, TimeSpan.FromHours(1), "http_503"), Ct))
            .ShouldBeTrue();

        var row = (await ReadOutboxRowsAsync(tenant, inboxEventId)).ShouldHaveSingleItem();
        row.State.ShouldBe(DeliveryState.Retrying);
        row.LastErrorCode.ShouldBe("http_503");
        row.ClaimToken.ShouldBeNull();
        row.NextAttemptAt.ShouldBeGreaterThan(claim.NextAttemptAt + TimeSpan.FromMinutes(59));
        (await store.ClaimAsync(1, LongLease, NoCap, Ct)).ShouldBeEmpty("the retry is not due for an hour");
    }

    [Fact]
    public async Task A_retry_with_no_delay_is_claimed_again_and_dead_letters_are_never_claimed()
    {
        var (tenant, inboxEventId) = await SeedAsync(2);
        var store = CreateOutboxStore(tenant);
        var claims = await store.ClaimAsync(2, LongLease, NoCap, Ct);

        (await store.CompleteAsync(claims[0].Id, claims[0].ClaimToken!.Value, new DeliveryOutcome(DeliveryState.Retrying, TimeSpan.Zero, "timeout"), Ct)).ShouldBeTrue();
        (await store.CompleteAsync(claims[1].Id, claims[1].ClaimToken!.Value, new DeliveryOutcome(DeliveryState.DeadLettered, null, "http_410"), Ct)).ShouldBeTrue();

        var reclaimed = (await store.ClaimAsync(10, LongLease, NoCap, Ct)).ShouldHaveSingleItem();
        reclaimed.Id.ShouldBe(claims[0].Id);
        reclaimed.AttemptCount.ShouldBe(2);
        (await ReadOutboxRowsAsync(tenant, inboxEventId)).Single(r => r.Id == claims[1].Id).State.ShouldBe(DeliveryState.DeadLettered);
    }

    [Fact]
    public async Task Complete_with_another_claims_token_or_an_unknown_row_changes_nothing()
    {
        var (tenant, inboxEventId) = await SeedAsync(1);
        var store = CreateOutboxStore(tenant);
        var claim = (await store.ClaimAsync(1, LongLease, NoCap, Ct)).ShouldHaveSingleItem();

        (await store.CompleteAsync(claim.Id, Guid.NewGuid(), Delivered, Ct)).ShouldBeFalse();
        (await store.CompleteAsync(Guid.NewGuid(), claim.ClaimToken!.Value, Delivered, Ct)).ShouldBeFalse();
        (await CreateOutboxStore("another-tenant").CompleteAsync(claim.Id, claim.ClaimToken!.Value, Delivered, Ct)).ShouldBeFalse();
        (await ReadOutboxRowsAsync(tenant, inboxEventId)).ShouldHaveSingleItem().State.ShouldBe(DeliveryState.Leased);
    }

    [Fact]
    public async Task Claim_and_complete_reject_arguments_the_state_machine_or_schema_would_not_allow()
    {
        var store = CreateOutboxStore(NewTenant());

        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => store.ClaimAsync(0, LongLease, NoCap, Ct));
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => store.ClaimAsync(1, TimeSpan.Zero, NoCap, Ct));
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => store.ClaimAsync(1, LongLease, 0, Ct));
        await Should.ThrowAsync<ArgumentNullException>(() => store.CompleteAsync(Guid.NewGuid(), Guid.NewGuid(), null!, Ct));
        var error = await Should.ThrowAsync<InvalidDeliveryTransitionException>(
            () => store.CompleteAsync(Guid.NewGuid(), Guid.NewGuid(), new DeliveryOutcome(DeliveryState.Cancelled, null, null), Ct));
        error.From.ShouldBe(DeliveryState.Leased);
        await Should.ThrowAsync<ArgumentException>(
            () => store.CompleteAsync(Guid.NewGuid(), Guid.NewGuid(), new DeliveryOutcome(DeliveryState.Retrying, null, "x"), Ct));
        await Should.ThrowAsync<ArgumentException>(
            () => store.CompleteAsync(Guid.NewGuid(), Guid.NewGuid(), new DeliveryOutcome(DeliveryState.Delivered, TimeSpan.FromSeconds(1), null), Ct));
        await Should.ThrowAsync<ArgumentOutOfRangeException>(
            () => store.CompleteAsync(Guid.NewGuid(), Guid.NewGuid(), new DeliveryOutcome(DeliveryState.Retrying, TimeSpan.FromSeconds(-1), "x"), Ct));
    }

    [Fact]
    public async Task A_paused_subscriptions_rows_are_never_claimed_and_spend_no_attempts_until_it_is_resumed()
    {
        var tenant = NewTenant();
        var (paused, eventIds) = await SeedDestinationAsync(tenant, 3);
        var (active, _) = await SeedDestinationAsync(tenant, 1);
        var store = CreateOutboxStore(tenant);
        await ChangeSubscriptionAsync(tenant, paused, s => s with { Paused = true });

        (await store.ClaimAsync(10, LongLease, NoCap, Ct)).ShouldHaveSingleItem().SubscriptionId.ShouldBe(active);
        (await store.ClaimAsync(10, LongLease, NoCap, Ct)).ShouldBeEmpty();
        (await ReadRowsAsync(tenant, eventIds)).ShouldAllBe(r => r.State == DeliveryState.Pending && r.AttemptCount == 0);

        await ChangeSubscriptionAsync(tenant, paused, s => s with { Paused = false });
        var resumed = await store.ClaimAsync(10, LongLease, NoCap, Ct);
        resumed.Count.ShouldBe(3);
        resumed.ShouldAllBe(r => r.SubscriptionId == paused && r.AttemptCount == 1);
    }

    [Fact]
    public async Task An_attempt_running_when_its_subscription_is_paused_finishes_but_is_not_reclaimed()
    {
        var tenant = NewTenant();
        var (subscription, _) = await SeedDestinationAsync(tenant, 2);
        var store = CreateOutboxStore(tenant);
        var running = (await store.ClaimAsync(1, LongLease, NoCap, Ct)).ShouldHaveSingleItem();
        var expiring = (await store.ClaimAsync(1, TimeSpan.FromMilliseconds(300), NoCap, Ct)).ShouldHaveSingleItem();
        await ChangeSubscriptionAsync(tenant, subscription, s => s with { Paused = true });
        await Task.Delay(TimeSpan.FromSeconds(1), Ct); // the second lease ends on the database clock

        (await store.CompleteAsync(running.Id, running.ClaimToken!.Value, Delivered, Ct)).ShouldBeTrue();
        (await store.ClaimAsync(10, LongLease, NoCap, Ct)).ShouldBeEmpty("an expired lease waits for the resume too");

        await ChangeSubscriptionAsync(tenant, subscription, s => s with { Paused = false });
        (await store.ClaimAsync(10, LongLease, NoCap, Ct)).ShouldHaveSingleItem().Id.ShouldBe(expiring.Id);
    }

    [Fact]
    public async Task A_row_written_just_after_its_subscription_was_deleted_is_never_claimed()
    {
        var tenant = NewTenant();
        var subscription = (await NewSubscriptionsAsync(tenant, 1)).Single();
        (await CreateSubscriptionStore(tenant).DeleteAsync(subscription, Ct)).ShouldBeTrue();
        var inboxEvent = NewEvent();
        (await CreateInboxStoreFor(tenant).AcceptAsync(inboxEvent, [subscription], Ct)).ShouldBe(AcceptResult.Accepted);

        (await CreateOutboxStore(tenant).ClaimAsync(10, LongLease, NoCap, Ct)).ShouldBeEmpty();

        var row = (await ReadOutboxRowsAsync(tenant, inboxEvent.Id)).ShouldHaveSingleItem();
        row.State.ShouldBe(DeliveryState.Pending);
        row.AttemptCount.ShouldBe(0);
    }

    [Fact]
    public async Task Paused_subscriptions_do_not_crowd_out_an_active_one_that_is_due_later()
    {
        var tenant = NewTenant();
        for (var i = 0; i < 6; i++)
        {
            var (paused, _) = await SeedDestinationAsync(tenant, 1);
            await ChangeSubscriptionAsync(tenant, paused, s => s with { Paused = true });
        }

        var (active, _) = await SeedDestinationAsync(tenant, 1);

        // A claim for one row reads only a few destinations, earliest due first.
        (await CreateOutboxStore(tenant).ClaimAsync(1, LongLease, NoCap, Ct)).ShouldHaveSingleItem().SubscriptionId.ShouldBe(active);
    }

    [Fact]
    public async Task A_claimed_row_carries_its_subscriptions_limits_as_they_are_now()
    {
        var tenant = NewTenant();
        var (first, _) = await SeedDestinationAsync(tenant, 1);
        var (second, _) = await SeedDestinationAsync(tenant, 1);
        await ChangeSubscriptionAsync(tenant, first, s => s with { MaxAttempts = 2, MaxAge = TimeSpan.FromSeconds(90) });
        await ChangeSubscriptionAsync(tenant, second, s => s with { MaxAttempts = 50, MaxAge = TimeSpan.FromDays(40) });
        var store = CreateOutboxStore(tenant);

        var claims = (await store.ClaimAsync(10, LongLease, NoCap, Ct)).ToDictionary(c => c.SubscriptionId);
        (claims[first].MaxAttempts, claims[first].MaxAge).ShouldBe((2, TimeSpan.FromSeconds(90)));
        (claims[second].MaxAttempts, claims[second].MaxAge).ShouldBe((50, TimeSpan.FromDays(40)));

        await ChangeSubscriptionAsync(tenant, first, s => s with { MaxAttempts = 9 });
        (await store.CompleteAsync(claims[first].Id, claims[first].ClaimToken!.Value, RetryNow, Ct)).ShouldBeTrue();
        (await store.ClaimAsync(10, LongLease, NoCap, Ct)).ShouldHaveSingleItem().MaxAttempts.ShouldBe(9, "a change applies to the next attempt");
    }

    [Fact]
    public async Task With_two_attempts_allowed_the_second_failure_dead_letters_while_another_subscription_retries()
    {
        var tenant = NewTenant();
        var (limited, limitedEvents) = await SeedDestinationAsync(tenant, 1);
        var (patient, patientEvents) = await SeedDestinationAsync(tenant, 1);
        await ChangeSubscriptionAsync(tenant, limited, s => s with { MaxAttempts = 2 });
        await ChangeSubscriptionAsync(tenant, patient, s => s with { MaxAttempts = 5 });
        var sink = new AlwaysFailingSink();
        var dispatcher = new Dispatcher(CreateOutboxStore(tenant), sink, new DispatcherOptions(), TimeProvider.System);

        (await dispatcher.RunOnceAsync(Ct)).ShouldBe(new DispatchSummary(2, 0, 2, 0));
        (await ReadRowsAsync(tenant, limitedEvents)).Single().State.ShouldBe(DeliveryState.Retrying);
        (await dispatcher.RunOnceAsync(Ct)).ShouldBe(new DispatchSummary(2, 0, 1, 0));

        var deadLettered = (await ReadRowsAsync(tenant, limitedEvents)).Single();
        deadLettered.State.ShouldBe(DeliveryState.DeadLettered);
        deadLettered.LastErrorCode.ShouldBe(AlwaysFailingSink.ErrorCode);
        (await ReadRowsAsync(tenant, patientEvents)).Single().State.ShouldBe(DeliveryState.Retrying);
        sink.Attempts.ShouldBe(4);
    }

    [Fact]
    public async Task Two_subscriptions_dead_letter_at_their_own_maximum_age()
    {
        var tenant = NewTenant();
        var (brief, briefEvents) = await SeedDestinationAsync(tenant, 1);
        var (patient, patientEvents) = await SeedDestinationAsync(tenant, 1);
        await ChangeSubscriptionAsync(tenant, brief, s => s with { MaxAge = TimeSpan.FromHours(1) });
        await ChangeSubscriptionAsync(tenant, patient, s => s with { MaxAge = TimeSpan.FromHours(3) });
        var sink = new AlwaysFailingSink();

        // The rows are written on the database clock; only the dispatcher's clock runs ahead.
        await DispatchAfterAsync(TimeSpan.FromHours(2));
        var aged = (await ReadRowsAsync(tenant, briefEvents)).Single();
        aged.State.ShouldBe(DeliveryState.DeadLettered);
        aged.LastErrorCode.ShouldBe(Dispatcher.MaxAgeErrorCode);
        (await ReadRowsAsync(tenant, patientEvents)).Single().State.ShouldBe(DeliveryState.Retrying);
        sink.Attempts.ShouldBe(1, "a row past its maximum age is not attempted");

        await DispatchAfterAsync(TimeSpan.FromHours(4));
        (await ReadRowsAsync(tenant, patientEvents)).Single().LastErrorCode.ShouldBe(Dispatcher.MaxAgeErrorCode);
        sink.Attempts.ShouldBe(1);

        Task DispatchAfterAsync(TimeSpan elapsed) =>
            new Dispatcher(CreateOutboxStore(tenant), sink, new DispatcherOptions(), new AheadClock(elapsed)).RunOnceAsync(Ct);
    }

    [Fact]
    public async Task Claims_beside_changes_and_deletes_of_their_subscriptions_never_deadlock()
    {
        var tenant = NewTenant();
        var subscriptions = new List<Guid>();
        for (var i = 0; i < 8; i++)
        {
            subscriptions.Add((await SeedDestinationAsync(tenant, 10)).Subscription);
        }

        using var changed = new CancellationTokenSource();
        var claiming = Enumerable.Range(0, 3).Select(async _ =>
        {
            var store = CreateOutboxStore(tenant);
            while (!changed.IsCancellationRequested)
            {
                foreach (var claim in await store.ClaimAsync(8, LongLease, 3, Ct))
                {
                    await store.CompleteAsync(claim.Id, claim.ClaimToken!.Value, RetryNow, Ct);
                }
            }
        }).ToArray();

        // A deadlock reaches the caller as an exception. Each change also moves the row in the index on the source.
        await Task.WhenAll(subscriptions.Select(async (id, i) =>
        {
            for (var round = 0; round < 15; round++)
            {
                await ChangeSubscriptionAsync(tenant, id, s => s with { Paused = !s.Paused, Source = s.Source == "github" ? "stripe" : "github" });
            }

            if (i % 2 == 0)
            {
                (await CreateSubscriptionStore(tenant).DeleteAsync(id, Ct)).ShouldBeTrue();
            }
        }));
        await changed.CancelAsync();
        await Task.WhenAll(claiming);

        (await CreateSubscriptionStore(tenant).ListAllAsync(Ct)).Count.ShouldBe(4);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DeliveryOutcome Delivered { get; } = new(DeliveryState.Delivered, null, null);

    private static string NewTenant() => "outbox-" + Guid.NewGuid().ToString("N")[..12];

    private async Task<(string Tenant, Guid InboxEventId)> SeedAsync(int deliveries)
    {
        var tenant = NewTenant();
        var inboxEvent = NewEvent();
        var subscriptions = await NewSubscriptionsAsync(tenant, deliveries);
        (await CreateInboxStoreFor(tenant).AcceptAsync(inboxEvent, subscriptions, Ct)).ShouldBe(AcceptResult.Accepted);
        return (tenant, inboxEvent.Id);
    }

    private async Task ChangeSubscriptionAsync(string tenant, Guid id, Func<Subscription, Subscription> change)
    {
        var store = CreateSubscriptionStore(tenant);
        (await store.UpdateAsync(change((await store.GetAsync(id, Ct)).ShouldNotBeNull()), Ct)).ShouldBeTrue();
    }

    /// <summary>A clock that runs a fixed time ahead of the real one.</summary>
    private sealed class AheadClock(TimeSpan ahead) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + ahead;
    }

    /// <summary>Fails every attempt and asks for an immediate retry.</summary>
    private sealed class AlwaysFailingSink : IDeliverySink
    {
        public const string ErrorCode = "http_503";

        private int _attempts;

        public int Attempts => _attempts;

        public Task<DeliveryAttemptResult> DeliverAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _attempts);
            return Task.FromResult(DeliveryAttemptResult.Failure(ErrorCode, TimeSpan.Zero));
        }
    }

    /// <summary>Counts attempts per row and flags any row attempted by two dispatchers at once.</summary>
    private sealed class RecordingSink : IDeliverySink
    {
        private readonly ConcurrentDictionary<Guid, byte> _inFlight = new();
        private int _overlaps;

        public ConcurrentDictionary<Guid, int> Attempts { get; } = new();

        public int Overlaps => _overlaps;

        public async Task<DeliveryAttemptResult> DeliverAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
        {
            if (!_inFlight.TryAdd(delivery.Id, 0))
            {
                Interlocked.Increment(ref _overlaps);
            }

            Attempts.AddOrUpdate(delivery.Id, 1, (_, count) => count + 1);
            await Task.Yield();
            _inFlight.TryRemove(delivery.Id, out _);
            return DeliveryAttemptResult.Success;
        }
    }
}
