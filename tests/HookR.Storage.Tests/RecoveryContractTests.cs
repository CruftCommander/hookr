using HookR.Core.Delivery;
using HookR.Core.Storage;
using Shouldly;

namespace HookR.Storage.Tests;

/// <summary>
/// Replay and dead-letter requeue (card M4-06). Every test seeds its own tenant, and both providers run the same tests.
/// </summary>
public abstract partial class StorageContractTests
{
    /// <summary>A recovery store working as <paramref name="tenantId"/>.</summary>
    protected abstract IDeliveryRecoveryStore CreateRecoveryStore(string tenantId);

    /// <summary>Sets one row's state and attempt count directly, past row-level security, to stage a scenario.</summary>
    protected abstract Task SetDeliveryAsync(string tenantId, Guid deliveryId, DeliveryState state, int attemptCount);

    [Fact]
    public async Task Replay_of_a_delivered_event_writes_a_new_pending_row_with_the_same_idempotency_key()
    {
        var (tenant, inboxEventId) = await SeedAsync(1);
        var outbox = CreateOutboxStore(tenant);
        var claim = (await outbox.ClaimAsync(1, LongLease, NoCap, Ct)).ShouldHaveSingleItem();
        (await outbox.CompleteAsync(claim.Id, claim.ClaimToken!.Value, Delivered, Ct)).ShouldBeTrue();
        var replayId = Guid.CreateVersion7();

        var result = await CreateRecoveryStore(tenant).ReplayAsync(inboxEventId, replayId, Ct);

        result.ShouldBe(new ReplayResult(ReplayStatus.Replayed, 1));
        var rows = await ReadOutboxRowsAsync(tenant, inboxEventId);
        rows.Count.ShouldBe(2);
        var original = rows.Single(r => r.Id == claim.Id);
        original.State.ShouldBe(DeliveryState.Delivered, "a replay never moves the original row");
        var replayed = rows.Single(r => r.Id != claim.Id);
        replayed.IdempotencyKey.ShouldBe(original.IdempotencyKey);
        replayed.IdempotencyKey.ShouldBe(inboxEventId.ToString());
        replayed.ReplayId.ShouldBe(replayId);
        replayed.SubscriptionId.ShouldBe(original.SubscriptionId);
        replayed.State.ShouldBe(DeliveryState.Pending);
        replayed.AttemptCount.ShouldBe(0);

        var next = (await outbox.ClaimAsync(10, LongLease, NoCap, Ct)).ShouldHaveSingleItem("the replayed row is due now");
        next.Id.ShouldBe(replayed.Id);
    }

    [Fact]
    public async Task Replay_writes_one_row_per_subscription_even_after_an_earlier_replay()
    {
        var (tenant, inboxEventId) = await SeedAsync(3);
        var store = CreateRecoveryStore(tenant);

        (await store.ReplayAsync(inboxEventId, Guid.CreateVersion7(), Ct)).ShouldBe(new ReplayResult(ReplayStatus.Replayed, 3));
        (await store.ReplayAsync(inboxEventId, Guid.CreateVersion7(), Ct)).ShouldBe(new ReplayResult(ReplayStatus.Replayed, 3));

        var rows = await ReadOutboxRowsAsync(tenant, inboxEventId);
        rows.Count.ShouldBe(9);
        rows.GroupBy(r => r.SubscriptionId).ShouldAllBe(group => group.Count() == 3);
    }

    [Fact]
    public async Task Replay_skips_a_subscription_with_a_cancelled_row()
    {
        var (tenant, inboxEventId) = await SeedAsync(2);
        var rows = await ReadOutboxRowsAsync(tenant, inboxEventId);
        var cancelled = rows[0];
        await SetDeliveryAsync(tenant, cancelled.Id, DeliveryState.Cancelled, 0);

        (await CreateRecoveryStore(tenant).ReplayAsync(inboxEventId, Guid.CreateVersion7(), Ct)).ShouldBe(new ReplayResult(ReplayStatus.Replayed, 1));

        var after = await ReadOutboxRowsAsync(tenant, inboxEventId);
        after.Count.ShouldBe(3);
        after.Count(r => r.SubscriptionId == cancelled.SubscriptionId).ShouldBe(1);
    }

    [Fact]
    public async Task Replay_skips_a_subscription_deleted_after_the_event_was_delivered_to_it()
    {
        var (tenant, inboxEventId) = await SeedAsync(2);
        var outbox = CreateOutboxStore(tenant);
        foreach (var claim in await outbox.ClaimAsync(2, LongLease, NoCap, Ct))
        {
            (await outbox.CompleteAsync(claim.Id, claim.ClaimToken!.Value, Delivered, Ct)).ShouldBeTrue();
        }

        var subscriptions = (await ReadOutboxRowsAsync(tenant, inboxEventId)).Select(r => r.SubscriptionId).ToList();
        var recovery = CreateRecoveryStore(tenant);

        (await CreateSubscriptionStore(tenant).DeleteAsync(subscriptions[0], Ct)).ShouldBeTrue();
        (await recovery.ReplayAsync(inboxEventId, Guid.CreateVersion7(), Ct)).ShouldBe(new ReplayResult(ReplayStatus.Replayed, 1));
        var rows = await ReadOutboxRowsAsync(tenant, inboxEventId);
        rows.Count(r => r.SubscriptionId == subscriptions[0]).ShouldBe(1, "only the row delivered before the delete");
        rows.Count(r => r.SubscriptionId == subscriptions[1]).ShouldBe(2);

        (await CreateSubscriptionStore(tenant).DeleteAsync(subscriptions[1], Ct)).ShouldBeTrue();
        (await recovery.ReplayAsync(inboxEventId, Guid.CreateVersion7(), Ct)).ShouldBe(new ReplayResult(ReplayStatus.NothingToReplay, 0));
        (await ReadOutboxRowsAsync(tenant, inboxEventId)).Count.ShouldBe(3);
    }

    [Fact]
    public async Task Replay_of_an_erased_event_writes_nothing()
    {
        var (tenant, inboxEventId) = await SeedAsync(2);
        var rows = await ReadOutboxRowsAsync(tenant, inboxEventId);
        await SetDeliveryAsync(tenant, rows[0].Id, DeliveryState.Erased, 0);

        (await CreateRecoveryStore(tenant).ReplayAsync(inboxEventId, Guid.CreateVersion7(), Ct)).ShouldBe(new ReplayResult(ReplayStatus.NothingToReplay, 0));
        (await ReadOutboxRowsAsync(tenant, inboxEventId)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task Replay_of_an_event_with_no_subscriptions_writes_nothing()
    {
        var (tenant, inboxEventId) = await SeedAsync(0);

        (await CreateRecoveryStore(tenant).ReplayAsync(inboxEventId, Guid.CreateVersion7(), Ct)).ShouldBe(new ReplayResult(ReplayStatus.NothingToReplay, 0));
    }

    [Fact]
    public async Task Replay_of_an_unknown_or_another_tenants_event_is_not_found()
    {
        var (tenant, inboxEventId) = await SeedAsync(1);

        (await CreateRecoveryStore(tenant).ReplayAsync(Guid.CreateVersion7(), Guid.CreateVersion7(), Ct)).Status.ShouldBe(ReplayStatus.NotFound);
        (await CreateRecoveryStore(NewTenant()).ReplayAsync(inboxEventId, Guid.CreateVersion7(), Ct)).Status.ShouldBe(ReplayStatus.NotFound);
        (await ReadOutboxRowsAsync(tenant, inboxEventId)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Requeue_dry_run_counts_dead_letters_and_changes_no_row()
    {
        var (tenant, inboxEventId, deadLetters) = await SeedDeadLettersAsync();
        var before = await ReadOutboxRowsAsync(tenant, inboxEventId);

        (await CreateRecoveryStore(tenant).CountDeadLettersAsync(new DeadLetterFilter(), Ct)).ShouldBe(deadLetters.Count);

        (await ReadOutboxRowsAsync(tenant, inboxEventId)).OrderBy(r => r.Id).ShouldBe(before.OrderBy(r => r.Id));
    }

    [Fact]
    public async Task Requeue_skips_a_dead_letter_that_another_transaction_holds_instead_of_waiting()
    {
        // A requeue changes many rows. If it waited for one while it held others, it could deadlock with a delete or
        // another requeue that took them in a different order.
        var (tenant, eventId) = await SeedAsync(deliveries: 2);
        var store = CreateOutboxStore(tenant);
        foreach (var claim in await store.ClaimAsync(2, LongLease, NoCap, Ct))
        {
            (await store.CompleteAsync(claim.Id, claim.ClaimToken!.Value, new(DeliveryState.DeadLettered, null, "http_500"), Ct)).ShouldBeTrue();
        }

        var recovery = CreateRecoveryStore(tenant);
        var held = (await ReadOutboxRowsAsync(tenant, eventId))[0];
        await using (await HoldDeliveriesLockAsync(tenant, held.SubscriptionId))
        {
            (await recovery.RequeueAsync(new DeadLetterFilter(), Ct).WaitAsync(Patience, Ct)).ShouldBe(1);
        }

        (await ReadOutboxRowsAsync(tenant, eventId)).Single(row => row.State == DeliveryState.DeadLettered).Id.ShouldBe(held.Id);
        (await recovery.RequeueAsync(new DeadLetterFilter(), Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task Requeue_moves_only_dead_letters_to_pending_resets_attempts_and_keeps_the_idempotency_key()
    {
        var (tenant, inboxEventId, deadLetters) = await SeedDeadLettersAsync();
        var before = await ReadOutboxRowsAsync(tenant, inboxEventId);

        (await CreateRecoveryStore(tenant).RequeueAsync(new DeadLetterFilter(), Ct)).ShouldBe(deadLetters.Count);

        var after = await ReadOutboxRowsAsync(tenant, inboxEventId);
        foreach (var row in after)
        {
            var old = before.Single(r => r.Id == row.Id);
            row.IdempotencyKey.ShouldBe(old.IdempotencyKey);
            if (deadLetters.Contains(row.Id))
            {
                row.State.ShouldBe(DeliveryState.Pending);
                row.AttemptCount.ShouldBe(0);
            }
            else
            {
                row.ShouldBe(old, "a row that was not dead-lettered never changes");
            }
        }

        (await CreateRecoveryStore(tenant).CountDeadLettersAsync(new DeadLetterFilter(), Ct)).ShouldBe(0);
        var claims = await CreateOutboxStore(tenant).ClaimAsync(10, LongLease, NoCap, Ct);
        var claimed = claims.Select(d => d.Id).ToList();
        claimed.Count.ShouldBe(3, "the two requeued rows and the one that was already pending");
        claimed.ShouldBeSubsetOf(after.Where(r => r.State == DeliveryState.Pending).Select(r => r.Id));
        deadLetters.ShouldBeSubsetOf(claimed, "requeued rows are due now");
        foreach (var claim in claims)
        {
            if (deadLetters.Contains(claim.Id))
            {
                claim.RequeuedAt.ShouldNotBeNull("a requeue restarts the maximum age");
                claim.RequeuedAt.Value.ShouldBeGreaterThan(claim.CreatedAt);
                claim.AgeFrom.ShouldBe(claim.RequeuedAt.Value);
            }
            else
            {
                claim.RequeuedAt.ShouldBeNull();
            }
        }
    }

    [Fact]
    public async Task Requeue_filter_matches_subscription_source_type_and_received_range()
    {
        var (tenant, inboxEventId, deadLetters) = await SeedDeadLettersAsync();
        var store = CreateRecoveryStore(tenant);
        var subscription = (await ReadOutboxRowsAsync(tenant, inboxEventId)).Single(r => r.Id == deadLetters[0]).SubscriptionId;
        var received = NewEvent().ReceivedAt;

        (await store.CountDeadLettersAsync(new DeadLetterFilter(SubscriptionId: subscription), Ct)).ShouldBe(1);
        (await store.CountDeadLettersAsync(new DeadLetterFilter(SubscriptionId: Guid.CreateVersion7()), Ct)).ShouldBe(0);
        (await store.CountDeadLettersAsync(new DeadLetterFilter(Source: "github"), Ct)).ShouldBe(2);
        (await store.CountDeadLettersAsync(new DeadLetterFilter(Source: "stripe"), Ct)).ShouldBe(0);
        (await store.CountDeadLettersAsync(new DeadLetterFilter(Type: "github.pull_request.opened"), Ct)).ShouldBe(2);
        (await store.CountDeadLettersAsync(new DeadLetterFilter(Type: "github.push"), Ct)).ShouldBe(0);
        (await store.CountDeadLettersAsync(new DeadLetterFilter(ReceivedFrom: received, ReceivedTo: received.AddSeconds(1)), Ct)).ShouldBe(2);
        (await store.CountDeadLettersAsync(new DeadLetterFilter(ReceivedFrom: received.AddSeconds(1)), Ct)).ShouldBe(0, "from is inclusive, and later");
        (await store.CountDeadLettersAsync(new DeadLetterFilter(ReceivedTo: received), Ct)).ShouldBe(0, "to is exclusive");

        (await store.RequeueAsync(new DeadLetterFilter(SubscriptionId: subscription, Source: "github"), Ct)).ShouldBe(1);
        (await ReadOutboxRowsAsync(tenant, inboxEventId)).Single(r => r.Id == deadLetters[0]).State.ShouldBe(DeliveryState.Pending);
        (await ReadOutboxRowsAsync(tenant, inboxEventId)).Single(r => r.Id == deadLetters[1]).State.ShouldBe(DeliveryState.DeadLettered);
    }

    [Fact]
    public async Task Requeue_never_touches_another_tenants_dead_letters()
    {
        var (tenant, inboxEventId, deadLetters) = await SeedDeadLettersAsync();

        (await CreateRecoveryStore(NewTenant()).CountDeadLettersAsync(new DeadLetterFilter(), Ct)).ShouldBe(0);
        (await CreateRecoveryStore(NewTenant()).RequeueAsync(new DeadLetterFilter(), Ct)).ShouldBe(0);

        (await ReadOutboxRowsAsync(tenant, inboxEventId)).Count(r => r.State == DeliveryState.DeadLettered).ShouldBe(deadLetters.Count);
    }

    [Fact]
    public async Task Recovery_store_rejects_a_null_filter()
    {
        var store = CreateRecoveryStore(NewTenant());

        await Should.ThrowAsync<ArgumentNullException>(() => store.CountDeadLettersAsync(null!, Ct));
        await Should.ThrowAsync<ArgumentNullException>(() => store.RequeueAsync(null!, Ct));
    }

    // One event with five rows: two dead letters, and one each Pending, Delivered, and Cancelled.
    private async Task<(string Tenant, Guid InboxEventId, IReadOnlyList<Guid> DeadLetters)> SeedDeadLettersAsync()
    {
        var (tenant, inboxEventId) = await SeedAsync(5);
        var rows = (await ReadOutboxRowsAsync(tenant, inboxEventId)).OrderBy(r => r.Id).ToList();
        await SetDeliveryAsync(tenant, rows[0].Id, DeliveryState.DeadLettered, 10);
        await SetDeliveryAsync(tenant, rows[1].Id, DeliveryState.DeadLettered, 7);
        await SetDeliveryAsync(tenant, rows[3].Id, DeliveryState.Delivered, 1);
        await SetDeliveryAsync(tenant, rows[4].Id, DeliveryState.Cancelled, 2);
        return (tenant, inboxEventId, [rows[0].Id, rows[1].Id]);
    }
}
