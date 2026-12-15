using System.Collections.Concurrent;
using HookR.Core.Delivery;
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

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DeliveryOutcome Delivered { get; } = new(DeliveryState.Delivered, null, null);

    private static string NewTenant() => "outbox-" + Guid.NewGuid().ToString("N")[..12];

    private async Task<(string Tenant, Guid InboxEventId)> SeedAsync(int deliveries)
    {
        var tenant = NewTenant();
        var inboxEvent = NewEvent();
        var subscriptions = Enumerable.Range(0, deliveries).Select(_ => Guid.CreateVersion7()).ToArray();
        (await CreateInboxStoreFor(tenant).AcceptAsync(inboxEvent, subscriptions, Ct)).ShouldBe(AcceptResult.Accepted);
        return (tenant, inboxEvent.Id);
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
