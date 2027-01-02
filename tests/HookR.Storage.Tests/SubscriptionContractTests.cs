using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Routing;
using HookR.Core.Storage;
using Shouldly;

namespace HookR.Storage.Tests;

/// <summary>
/// The subscription store (card P-05, ADR 0008), against both providers. Every test uses its own tenant, so a list
/// never shows a subscription another test wrote.
/// </summary>
public abstract partial class StorageContractTests
{
    /// <summary>A subscription store acting as <paramref name="tenantId"/>.</summary>
    protected abstract ISubscriptionStore CreateSubscriptionStore(string tenantId);

    /// <summary>The columns the store never returns, read past row-level security, deleted rows included.</summary>
    protected abstract Task<StoredSubscription> ReadSubscriptionRowAsync(Guid id);

    protected abstract Task SetSigningSecretRefsAsync(Guid id, string signingSecretRefs);

    [Fact]
    public async Task A_created_subscription_reads_back_with_every_field()
    {
        var tenant = NewTenant();
        var store = CreateSubscriptionStore(tenant);
        var subscription = NewSubscription() with
        {
            EventTypePatterns = ["pull_request.*", "push"],
            AttributeFilter = new Dictionary<string, string> { ["datacontenttype"] = "application/json", ["region"] = "h\u00e9llo" },
            Destination = Destination("""{"url": "https://example.com/hooks?a=1&b=2", "headers": {"x-team": "orders"}}"""),
            MaxAttempts = 7,
            MaxAge = TimeSpan.FromDays(40) + TimeSpan.FromSeconds(1),
            Paused = true,
            UpdatedAt = ReceivedAt.AddMinutes(5),
        };

        await store.CreateAsync(subscription, Ct);

        ShouldMatch((await store.GetAsync(subscription.Id, Ct)).ShouldNotBeNull(), subscription);
        var row = await ReadSubscriptionRowAsync(subscription.Id);
        row.TenantId.ShouldBe(tenant);
        row.DestinationKey.ShouldBe(DestinationCircuit.KeyFor(subscription.Id));
        row.SigningSecretRefs.ShouldBeNull("the card that signs outbound requests fills it");
        row.DeletedAt.ShouldBeNull();
    }

    [Fact]
    public async Task An_empty_filter_is_stored_as_null_and_reads_back_empty()
    {
        var store = CreateSubscriptionStore(NewTenant());
        var subscription = NewSubscription();

        await store.CreateAsync(subscription, Ct);

        (await ReadSubscriptionRowAsync(subscription.Id)).AttributeFilter.ShouldBeNull();
        (await store.GetAsync(subscription.Id, Ct)).ShouldNotBeNull().AttributeFilter.ShouldBeEmpty();
    }

    [Fact]
    public async Task Times_with_an_offset_read_back_as_the_same_instant()
    {
        var store = CreateSubscriptionStore(NewTenant());
        var local = new DateTimeOffset(2026, 12, 13, 13, 0, 0, TimeSpan.FromHours(-5));
        var subscription = NewSubscription() with { CreatedAt = local, UpdatedAt = local };

        await store.CreateAsync(subscription, Ct);

        var stored = (await store.GetAsync(subscription.Id, Ct)).ShouldNotBeNull();
        stored.CreatedAt.ShouldBe(local);
        stored.CreatedAt.Offset.ShouldBe(TimeSpan.Zero);
    }

    [Fact]
    public async Task List_returns_one_source_in_id_order_with_paused_ones_and_without_deleted_ones()
    {
        var store = CreateSubscriptionStore(NewTenant());

        // Ids whose first and last bytes sort in opposite orders: SQL Server alone would return them the other way round.
        var random = Guid.NewGuid().ToString("N")[..8];
        var first = NewSubscription() with { Id = new Guid($"01900000-0001-7000-8000-ff00{random}"), Paused = true };
        var second = NewSubscription() with { Id = new Guid($"01900000-0002-7000-8000-0000{random}") };
        var deleted = NewSubscription();
        var other = NewSubscription() with { Source = "stripe" };
        foreach (var subscription in new[] { second, other, deleted, first })
        {
            await store.CreateAsync(subscription, Ct);
        }

        (await store.DeleteAsync(deleted.Id, Ct)).ShouldBeTrue();

        (await store.ListAsync("github", Ct)).Select(s => s.Id).ShouldBe([first.Id, second.Id]);
        (await store.ListAsync("stripe", Ct)).Select(s => s.Id).ShouldBe([other.Id]);
        (await store.ListAsync("shopify", Ct)).ShouldBeEmpty();
        (await store.ListAllAsync(Ct)).Select(s => s.Id).ShouldBe(new[] { first.Id, second.Id, other.Id }.Order());
    }

    [Fact]
    public async Task Update_replaces_every_field_except_the_id_the_created_time_and_the_secret_names()
    {
        var store = CreateSubscriptionStore(NewTenant());
        var original = NewSubscription();
        var untouched = NewSubscription();
        await store.CreateAsync(original, Ct);
        await store.CreateAsync(untouched, Ct);
        await SetSigningSecretRefsAsync(original.Id, """["orders-key"]""");
        var changed = new Subscription(
            original.Id,
            "stripe",
            ["invoice.*"],
            new Dictionary<string, string> { ["region"] = "eu" },
            new SubscriptionDestination("sqs", JsonSerializer.SerializeToElement(new { queue = "orders" })),
            MaxAttempts: 3,
            MaxAge: TimeSpan.FromHours(1),
            Paused: true,
            CreatedAt: original.CreatedAt.AddDays(9),
            UpdatedAt: original.UpdatedAt.AddDays(1));

        (await store.UpdateAsync(changed, Ct)).ShouldBeTrue();

        ShouldMatch((await store.GetAsync(original.Id, Ct)).ShouldNotBeNull(), changed with { CreatedAt = original.CreatedAt });
        ShouldMatch((await store.GetAsync(untouched.Id, Ct)).ShouldNotBeNull(), untouched);
        (await ReadSubscriptionRowAsync(original.Id)).SigningSecretRefs.ShouldBe("""["orders-key"]""");
    }

    [Fact]
    public async Task A_deleted_or_unknown_subscription_cannot_be_read_updated_or_deleted()
    {
        var store = CreateSubscriptionStore(NewTenant());
        var deleted = NewSubscription();
        await store.CreateAsync(deleted, Ct);
        (await store.DeleteAsync(deleted.Id, Ct)).ShouldBeTrue();
        var deletedAt = (await ReadSubscriptionRowAsync(deleted.Id)).DeletedAt.ShouldNotBeNull();

        foreach (var subscription in new[] { deleted, NewSubscription() })
        {
            (await store.GetAsync(subscription.Id, Ct)).ShouldBeNull();
            (await store.UpdateAsync(subscription with { Paused = true }, Ct)).ShouldBeFalse();
            (await store.DeleteAsync(subscription.Id, Ct)).ShouldBeFalse();
        }

        (await ReadSubscriptionRowAsync(deleted.Id)).DeletedAt.ShouldBe(deletedAt, "a second delete changes nothing");
    }

    [Fact]
    public async Task Another_tenant_cannot_read_update_or_delete_a_subscription()
    {
        var owner = NewTenant();
        var (subscription, eventIds) = await SeedDestinationAsync(owner, 1);
        var stored = (await CreateSubscriptionStore(owner).GetAsync(subscription, Ct)).ShouldNotBeNull();
        var intruder = CreateSubscriptionStore(NewTenant());

        (await intruder.GetAsync(subscription, Ct)).ShouldBeNull();
        (await intruder.ListAllAsync(Ct)).ShouldBeEmpty();
        (await intruder.UpdateAsync(stored with { Paused = true }, Ct)).ShouldBeFalse();
        (await intruder.DeleteAsync(subscription, Ct)).ShouldBeFalse();

        ShouldMatch((await CreateSubscriptionStore(owner).GetAsync(subscription, Ct)).ShouldNotBeNull(), stored);
        (await ReadRowsAsync(owner, eventIds)).Single().State.ShouldBe(DeliveryState.Pending);
    }

    [Fact]
    public async Task Delete_cancels_every_unfinished_delivery_with_a_new_claim_token_and_keeps_the_rest()
    {
        var tenant = NewTenant();
        DeliveryState[] states = [DeliveryState.Pending, DeliveryState.Leased, DeliveryState.Retrying, DeliveryState.DeadLettered, DeliveryState.Delivered, DeliveryState.Erased];
        var (subscription, eventIds) = await SeedDestinationAsync(tenant, states.Length);
        var (other, otherEvents) = await SeedDestinationAsync(tenant, 1);
        var claimed = (await CreateOutboxStore(tenant).ClaimAsync(50, LongLease, NoCap, Ct)).ToDictionary(c => c.InboxEventId);
        claimed.Count.ShouldBe(states.Length + 1);
        for (var i = 0; i < states.Length; i++)
        {
            await SetDeliveryAsync(tenant, claimed[eventIds[i]].Id, states[i], attemptCount: 1);
        }

        (await CreateSubscriptionStore(tenant).DeleteAsync(subscription, Ct)).ShouldBeTrue();

        for (var i = 0; i < states.Length; i++)
        {
            var row = (await ReadOutboxRowsAsync(tenant, eventIds[i])).Single();
            var claim = claimed[eventIds[i]];
            if (states[i] is DeliveryState.Delivered or DeliveryState.Erased)
            {
                row.State.ShouldBe(states[i]);
                row.ClaimToken.ShouldBe(claim.ClaimToken);
            }
            else
            {
                row.State.ShouldBe(DeliveryState.Cancelled, states[i].ToString());
                row.ClaimToken.ShouldNotBeNull().ShouldNotBe(claim.ClaimToken!.Value);
                row.LeaseExpiresAt.ShouldBeNull();
            }
        }

        var kept = (await ReadOutboxRowsAsync(tenant, otherEvents.Single())).Single();
        kept.SubscriptionId.ShouldBe(other);
        kept.State.ShouldBe(DeliveryState.Leased);
        kept.ClaimToken.ShouldBe(claimed[otherEvents.Single()].ClaimToken);
    }

    [Fact]
    public async Task After_a_delete_a_running_attempt_cannot_complete_and_a_replay_writes_no_row()
    {
        var tenant = NewTenant();
        var (subscription, eventIds) = await SeedDestinationAsync(tenant, 1);
        var outbox = CreateOutboxStore(tenant);
        var claim = (await outbox.ClaimAsync(1, LongLease, NoCap, Ct)).Single();

        (await CreateSubscriptionStore(tenant).DeleteAsync(subscription, Ct)).ShouldBeTrue();

        (await outbox.CompleteAsync(claim.Id, claim.ClaimToken!.Value, Delivered, Ct)).ShouldBeFalse();
        (await CreateRecoveryStore(tenant).ReplayAsync(eventIds.Single(), Guid.CreateVersion7(), Ct))
            .ShouldBe(new ReplayResult(ReplayStatus.NothingToReplay, 0));
        (await CreateRecoveryStore(tenant).RequeueAsync(new DeadLetterFilter(), Ct)).ShouldBe(0);
        (await outbox.ClaimAsync(10, LongLease, NoCap, Ct)).ShouldBeEmpty();
        (await ReadRowsAsync(tenant, eventIds)).Single().State.ShouldBe(DeliveryState.Cancelled);
    }

    [Fact]
    public async Task A_delete_waits_for_whoever_holds_the_destination_and_then_finishes()
    {
        var tenant = NewTenant();
        var (subscription, eventIds) = await SeedDestinationAsync(tenant, 1);
        await CreateOutboxStore(tenant).ClaimAsync(1, LongLease, NoCap, Ct);

        Task<bool> delete;
        await using (await HoldDestinationLockAsync(tenant, DestinationCircuit.KeyFor(subscription)))
        {
            delete = CreateSubscriptionStore(tenant).DeleteAsync(subscription, Ct);
            (await Task.WhenAny(delete, Task.Delay(TimeSpan.FromMilliseconds(500), Ct))).ShouldNotBe(delete, "the lock is held");
        }

        (await delete).ShouldBeTrue();
        (await ReadRowsAsync(tenant, eventIds)).Single().State.ShouldBe(DeliveryState.Cancelled);
    }

    [Fact]
    public async Task Of_two_deletes_at_once_exactly_one_succeeds()
    {
        var tenant = NewTenant();
        for (var round = 0; round < 5; round++)
        {
            var (subscription, _) = await SeedDestinationAsync(tenant, 3);

            var results = await Task.WhenAll(
                Enumerable.Range(0, 4).Select(_ => CreateSubscriptionStore(tenant).DeleteAsync(subscription, Ct)));

            results.Count(deleted => deleted).ShouldBe(1);
        }
    }

    [Fact]
    public async Task Deletes_running_beside_claims_and_new_events_never_deadlock()
    {
        var tenant = NewTenant();
        var subscriptions = await NewSubscriptionsAsync(tenant, 12);
        var inbox = CreateInboxStoreFor(tenant);
        await inbox.AcceptAsync(NewEvent(), subscriptions, Ct);
        var store = CreateSubscriptionStore(tenant);

        // A deadlock reaches the caller as an exception, so finishing is the assertion.
        await Task.WhenAll(
            Task.WhenAll(subscriptions.Select(id => store.DeleteAsync(id, Ct))),
            Task.WhenAll(Enumerable.Range(0, 20).Select(_ => inbox.AcceptAsync(NewEvent(), subscriptions, Ct))),
            Task.WhenAll(Enumerable.Range(0, 10).Select(_ => CreateOutboxStore(tenant).ClaimAsync(20, LongLease, NoCap, Ct))));

        (await store.ListAllAsync(Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task An_outbox_row_for_an_unknown_subscription_fails_to_insert_and_stores_nothing()
    {
        var inboxEvent = NewEvent();

        await Should.ThrowAsync<Exception>(() => CreateInboxStore().AcceptAsync(inboxEvent, [Guid.CreateVersion7()], Ct));

        (await CountInboxRowsAsync(inboxEvent.Id)).ShouldBe(0);
        (await ReadOutboxRowsAsync(inboxEvent.Id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_subscription_store_rejects_missing_arguments()
    {
        var store = CreateSubscriptionStore(NewTenant());

        await Should.ThrowAsync<ArgumentNullException>(() => store.CreateAsync(null!, Ct));
        await Should.ThrowAsync<ArgumentNullException>(() => store.UpdateAsync(null!, Ct));
        await Should.ThrowAsync<ArgumentNullException>(() => store.ListAsync(null!, Ct));
        await Should.ThrowAsync<ArgumentException>(() => store.ListAsync(string.Empty, Ct));
    }

    [Fact]
    public async Task A_delete_beside_completions_of_its_leased_rows_never_deadlocks()
    {
        // A completion takes the row and then its index entries. A delete that took them the other way round deadlocked.
        for (var round = 0; round < 12; round++)
        {
            var tenant = NewTenant();
            var (subscription, _) = await SeedDestinationAsync(tenant, 30);
            var store = CreateOutboxStore(tenant);
            var claimed = await store.ClaimAsync(30, LongLease, NoCap, Ct);
            claimed.Count.ShouldBe(30);

            var completing = claimed.Select(row => Task.Run(() => store.CompleteAsync(row.Id, row.ClaimToken!.Value, RetryNow, Ct), Ct)).ToArray();
            var deleting = Task.Run(() => CreateSubscriptionStore(tenant).DeleteAsync(subscription, Ct), Ct);

            // A deadlock reaches the caller as an exception. Whichever side wins a row, the delete leaves none waiting.
            await Task.WhenAll(completing);
            (await deleting).ShouldBeTrue();
            (await ReadRowsAsync(tenant, claimed.Select(row => row.InboxEventId))).ShouldAllBe(row => row.State == DeliveryState.Cancelled);
        }
    }

    [Fact]
    public async Task Claims_beside_completions_for_the_same_destination_never_deadlock()
    {
        // A claim counts the destination's leased rows while completions move rows out of that state.
        for (var round = 0; round < 12; round++)
        {
            var tenant = NewTenant();
            await SeedDestinationAsync(tenant, 60);
            var store = CreateOutboxStore(tenant);
            var claimed = await store.ClaimAsync(30, LongLease, NoCap, Ct);

            var completing = claimed.Select(row => Task.Run(() => store.CompleteAsync(row.Id, row.ClaimToken!.Value, Delivered, Ct), Ct)).ToArray();
            var claiming = Enumerable.Range(0, 10).Select(_ => Task.Run(() => store.ClaimAsync(3, LongLease, NoCap, Ct), Ct)).ToArray();

            (await Task.WhenAll(completing)).ShouldAllBe(completed => completed);
            (await Task.WhenAll(claiming)).Sum(rows => rows.Count).ShouldBe(30);
        }
    }

    protected internal static Subscription NewSubscription() => new(
        Guid.CreateVersion7(),
        Source: "github",
        EventTypePatterns: ["*"],
        AttributeFilter: new Dictionary<string, string>(),
        Destination: Destination("""{"url": "https://example.com/hooks"}"""),
        MaxAttempts: 10,
        MaxAge: TimeSpan.FromHours(24),
        Paused: false,
        CreatedAt: ReceivedAt,
        UpdatedAt: ReceivedAt);

    /// <summary>Writes new subscriptions, which every outbox row needs first, and returns their ids.</summary>
    protected internal static async Task<IReadOnlyList<Guid>> NewSubscriptionsAsync(ISubscriptionStore store, int count)
    {
        var ids = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var subscription = NewSubscription();
            await store.CreateAsync(subscription, Ct);
            ids.Add(subscription.Id);
        }

        return ids;
    }

    protected Task<IReadOnlyList<Guid>> NewSubscriptionsAsync(string tenant, int count) =>
        NewSubscriptionsAsync(CreateSubscriptionStore(tenant), count);

    private static SubscriptionDestination Destination(string settings) =>
        new("http", JsonSerializer.Deserialize<JsonElement>(settings));

    private static void ShouldMatch(Subscription actual, Subscription expected)
    {
        // The collections and the JSON compare by content, which record equality does not do.
        actual.EventTypePatterns.ShouldBe(expected.EventTypePatterns);
        actual.AttributeFilter.OrderBy(entry => entry.Key).ShouldBe(expected.AttributeFilter.OrderBy(entry => entry.Key));
        actual.Destination.Kind.ShouldBe(expected.Destination.Kind);
        JsonElement.DeepEquals(actual.Destination.Settings, expected.Destination.Settings).ShouldBeTrue(actual.Destination.Settings.GetRawText());
        (actual with
        {
            EventTypePatterns = expected.EventTypePatterns,
            AttributeFilter = expected.AttributeFilter,
            Destination = expected.Destination,
        }).ShouldBe(expected);
    }

    protected sealed record StoredSubscription(
        string TenantId, string? AttributeFilter, string DestinationKey, string? SigningSecretRefs, DateTimeOffset? DeletedAt);
}
