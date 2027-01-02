using HookR.Core.Delivery;
using HookR.Core.Routing;
using HookR.Core.Storage;
using Shouldly;

namespace HookR.Storage.Tests;

/// <summary>
/// Replay by filter (card P-19). Every test seeds its own tenant, and both providers run the same tests.
/// </summary>
public abstract partial class StorageContractTests
{
    private const int Plenty = 100;

    private static ReplayFilter Everything => new(ReceivedAt.AddDays(-1), ReceivedAt.AddDays(1));

    /// <summary>A filtered replay store working as <paramref name="tenantId"/>.</summary>
    protected abstract IFilteredReplayStore CreateFilteredReplayStore(string tenantId);

    [Fact]
    public async Task A_new_subscription_catches_up_on_the_stored_events_it_matches()
    {
        var tenant = NewTenant();
        var matching = new List<Guid>
        {
            await StoreAsync(tenant, "github.pull_request.opened"),
            await StoreAsync(tenant, "github.pull_request.closed"),
            await StoreAsync(tenant, "github.pull_request.review.submitted"),
        };
        var other = await StoreAsync(tenant, "github.push");
        var subscription = await SubscribeAsync(tenant, s => s with { EventTypePatterns = ["pull_request.*"] });
        var store = CreateFilteredReplayStore(tenant);
        var filter = Everything with { SubscriptionId = subscription };
        var replayId = Guid.CreateVersion7();

        (await store.CountAsync(filter, Ct)).ShouldBe(new FilteredReplayResult(FilteredReplayStatus.Counted, 3));
        foreach (var eventId in matching)
        {
            (await ReadOutboxRowsAsync(tenant, eventId)).ShouldBeEmpty("a dry run writes nothing");
        }

        (await store.ReplayAsync(filter, replayId, Plenty, Ct)).ShouldBe(new FilteredReplayResult(FilteredReplayStatus.Replayed, 3));
        foreach (var eventId in matching)
        {
            var row = (await ReadOutboxRowsAsync(tenant, eventId)).ShouldHaveSingleItem();
            (row.SubscriptionId, row.State, row.ReplayId, row.IdempotencyKey, row.AttemptCount)
                .ShouldBe((subscription, DeliveryState.Pending, replayId, eventId.ToString(), 0));
        }

        (await ReadOutboxRowsAsync(tenant, other)).ShouldBeEmpty();
        (await CreateOutboxStore(tenant).ClaimAsync(10, LongLease, NoCap, Ct)).Select(claim => claim.InboxEventId)
            .ShouldBe(matching, ignoreOrder: true, "the replayed deliveries are due now");
    }

    [Fact]
    public async Task A_named_subscription_gets_an_event_again_even_if_it_had_it_and_no_other_subscription_does()
    {
        var (tenant, eventId) = await SeedAsync(deliveries: 2);
        var named = (await ReadOutboxRowsAsync(tenant, eventId))[0].SubscriptionId;
        var store = CreateFilteredReplayStore(tenant);

        (await store.ReplayAsync(Everything with { SubscriptionId = named }, Guid.CreateVersion7(), Plenty, Ct)).Count.ShouldBe(1);
        (await store.ReplayAsync(Everything with { SubscriptionId = named }, Guid.CreateVersion7(), Plenty, Ct)).Count.ShouldBe(1);

        var rows = await ReadOutboxRowsAsync(tenant, eventId);
        rows.Count(row => row.SubscriptionId == named).ShouldBe(3);
        rows.Count.ShouldBe(4);
    }

    [Fact]
    public async Task A_named_subscription_is_matched_by_its_source_and_its_attribute_filter_as_they_are_now()
    {
        var tenant = NewTenant();
        var wanted = await StoreAsync(tenant, change: e => e with { Extensions = new Dictionary<string, string> { ["resourceversion"] = "3" } });
        await StoreAsync(tenant, change: e => e with { Extensions = new Dictionary<string, string> { ["resourceversion"] = "4" } });
        await StoreAsync(tenant, change: e => e with { Extensions = new Dictionary<string, string> { ["resourceversion"] = "3" }, DataContentType = "text/plain" });
        await StoreAsync(tenant, "stripe.charge.failed", e => e with { Source = "stripe", Extensions = new Dictionary<string, string> { ["resourceversion"] = "3" } });
        var subscription = await SubscribeAsync(tenant, s => s with { AttributeFilter = new Dictionary<string, string> { ["resourceversion"] = "nothing" } });
        var store = CreateFilteredReplayStore(tenant);
        var filter = Everything with { SubscriptionId = subscription };

        (await store.CountAsync(filter, Ct)).Count.ShouldBe(0);
        await ChangeSubscriptionAsync(tenant, subscription, s => s with
        {
            AttributeFilter = new Dictionary<string, string> { ["resourceversion"] = "3", ["datacontenttype"] = "application/json" },
        });
        (await store.ReplayAsync(filter, Guid.CreateVersion7(), Plenty, Ct)).Count.ShouldBe(1);

        (await ReadOutboxRowsAsync(tenant, wanted)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Without_a_subscription_each_event_goes_once_to_the_live_subscriptions_it_went_to()
    {
        var (tenant, eventId) = await SeedAsync(deliveries: 3);
        var never = await StoreAsync(tenant);
        var newcomer = await SubscribeAsync(tenant);
        var subscriptions = (await ReadOutboxRowsAsync(tenant, eventId)).Select(row => row.SubscriptionId).ToList();
        foreach (var claim in await CreateOutboxStore(tenant).ClaimAsync(10, LongLease, NoCap, Ct))
        {
            (await CreateOutboxStore(tenant).CompleteAsync(claim.Id, claim.ClaimToken!.Value, Delivered, Ct)).ShouldBeTrue();
        }

        // Delivered before the delete, so no cancelled row says that the subscription is gone.
        (await CreateSubscriptionStore(tenant).DeleteAsync(subscriptions[0], Ct)).ShouldBeTrue();
        var store = CreateFilteredReplayStore(tenant);

        (await store.CountAsync(Everything, Ct)).ShouldBe(new FilteredReplayResult(FilteredReplayStatus.Counted, 2));
        (await store.ReplayAsync(Everything, Guid.CreateVersion7(), Plenty, Ct)).Count.ShouldBe(2);
        (await store.ReplayAsync(Everything, Guid.CreateVersion7(), Plenty, Ct)).Count.ShouldBe(2, "once for each subscription, not for each row");

        var rows = await ReadOutboxRowsAsync(tenant, eventId);
        rows.Count(row => row.SubscriptionId == subscriptions[0]).ShouldBe(1);
        rows.Count(row => row.SubscriptionId == subscriptions[1]).ShouldBe(3);
        rows.Count(row => row.SubscriptionId == subscriptions[2]).ShouldBe(3);
        rows.ShouldNotContain(row => row.SubscriptionId == newcomer);
        (await ReadOutboxRowsAsync(tenant, never)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Without_a_subscription_one_with_a_cancelled_delivery_of_the_event_is_left_out_as_in_a_single_replay()
    {
        var (tenant, eventId) = await SeedAsync(deliveries: 2);
        var cancelled = (await ReadOutboxRowsAsync(tenant, eventId))[0];
        await SetDeliveryAsync(tenant, cancelled.Id, DeliveryState.Cancelled, 0);

        (await CreateFilteredReplayStore(tenant).ReplayAsync(Everything, Guid.CreateVersion7(), Plenty, Ct)).Count.ShouldBe(1);

        (await ReadOutboxRowsAsync(tenant, eventId)).Count(row => row.SubscriptionId == cancelled.SubscriptionId).ShouldBe(1);
    }

    [Fact]
    public async Task An_event_with_an_erased_delivery_is_never_replayed()
    {
        var (tenant, eventId) = await SeedAsync(deliveries: 2);
        await SetDeliveryAsync(tenant, (await ReadOutboxRowsAsync(tenant, eventId))[0].Id, DeliveryState.Erased, 0);
        var subscription = await SubscribeAsync(tenant);
        var store = CreateFilteredReplayStore(tenant);

        foreach (var filter in new[] { Everything, Everything with { SubscriptionId = subscription } })
        {
            (await store.CountAsync(filter, Ct)).Count.ShouldBe(0);
            (await store.ReplayAsync(filter, Guid.CreateVersion7(), Plenty, Ct)).ShouldBe(new FilteredReplayResult(FilteredReplayStatus.Replayed, 0));
        }

        (await ReadOutboxRowsAsync(tenant, eventId)).Count.ShouldBe(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_delivery_over_the_limit_writes_nothing_and_the_count_says_how_many(bool named)
    {
        var (tenant, eventId) = await SeedAsync(deliveries: named ? 0 : 3);
        var events = new List<Guid> { eventId };
        var filter = Everything;
        if (named)
        {
            events.AddRange([await StoreAsync(tenant), await StoreAsync(tenant)]);
            filter = filter with { SubscriptionId = await SubscribeAsync(tenant) };
        }

        var store = CreateFilteredReplayStore(tenant);

        (await store.ReplayAsync(filter, Guid.CreateVersion7(), 2, Ct)).ShouldBe(new FilteredReplayResult(FilteredReplayStatus.TooMany, 3));
        foreach (var id in events)
        {
            (await ReadOutboxRowsAsync(tenant, id)).ShouldAllBe(row => row.ReplayId == null);
        }

        (await store.ReplayAsync(filter, Guid.CreateVersion7(), 3, Ct)).ShouldBe(new FilteredReplayResult(FilteredReplayStatus.Replayed, 3));
    }

    [Fact]
    public async Task The_filter_matches_source_type_and_received_range()
    {
        var (tenant, _) = await SeedAsync(deliveries: 1);
        var store = CreateFilteredReplayStore(tenant);
        var subscription = await SubscribeAsync(tenant);

        foreach (var filter in new[] { Everything, Everything with { SubscriptionId = subscription } })
        {
            (await CountAsync(filter with { Source = "github" })).ShouldBe(1);
            (await CountAsync(filter with { Source = "stripe" })).ShouldBe(0);
            (await CountAsync(filter with { Type = "github.pull_request.opened" })).ShouldBe(1);
            (await CountAsync(filter with { Type = "github.pull_request" })).ShouldBe(0);
            (await CountAsync(filter with { ReceivedFrom = ReceivedAt, ReceivedTo = ReceivedAt.AddSeconds(1) })).ShouldBe(1, "from is inclusive");
            (await CountAsync(filter with { ReceivedFrom = ReceivedAt.AddSeconds(1) })).ShouldBe(0);
            (await CountAsync(filter with { ReceivedTo = ReceivedAt })).ShouldBe(0, "to is exclusive");
            (await CountAsync(filter with { ReceivedFrom = ReceivedAt.ToOffset(TimeSpan.FromHours(-5)) })).ShouldBe(1, "any offset works");
        }

        async Task<int> CountAsync(ReplayFilter filter) => (await store.CountAsync(filter, Ct)).Count;
    }

    [Fact]
    public async Task An_unknown_deleted_or_other_tenants_subscription_is_not_found_and_gets_nothing()
    {
        var (tenant, eventId) = await SeedAsync(deliveries: 0);
        var deleted = await SubscribeAsync(tenant);
        (await CreateSubscriptionStore(tenant).DeleteAsync(deleted, Ct)).ShouldBeTrue();
        var theirs = await SubscribeAsync(NewTenant());
        var store = CreateFilteredReplayStore(tenant);

        foreach (var id in new[] { Guid.CreateVersion7(), deleted, theirs })
        {
            var filter = Everything with { SubscriptionId = id };
            (await store.CountAsync(filter, Ct)).ShouldBe(new FilteredReplayResult(FilteredReplayStatus.SubscriptionNotFound, 0));
            (await store.ReplayAsync(filter, Guid.CreateVersion7(), Plenty, Ct)).Status.ShouldBe(FilteredReplayStatus.SubscriptionNotFound);
        }

        (await ReadOutboxRowsAsync(tenant, eventId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_paused_subscriptions_replayed_deliveries_wait_until_it_resumes()
    {
        var (tenant, eventId) = await SeedAsync(deliveries: 0);
        var subscription = await SubscribeAsync(tenant, s => s with { Paused = true });

        (await CreateFilteredReplayStore(tenant).ReplayAsync(Everything with { SubscriptionId = subscription }, Guid.CreateVersion7(), Plenty, Ct)).Count.ShouldBe(1);

        (await CreateOutboxStore(tenant).ClaimAsync(10, LongLease, NoCap, Ct)).ShouldBeEmpty();
        await ChangeSubscriptionAsync(tenant, subscription, s => s with { Paused = false });
        (await CreateOutboxStore(tenant).ClaimAsync(10, LongLease, NoCap, Ct)).ShouldHaveSingleItem().InboxEventId.ShouldBe(eventId);
    }

    [Fact]
    public async Task Filtered_replay_rejects_a_null_filter_and_a_limit_below_one()
    {
        var store = CreateFilteredReplayStore(NewTenant());

        await Should.ThrowAsync<ArgumentNullException>(() => store.CountAsync(null!, Ct));
        await Should.ThrowAsync<ArgumentNullException>(() => store.ReplayAsync(null!, Guid.CreateVersion7(), 1, Ct));
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => store.ReplayAsync(Everything, Guid.CreateVersion7(), 0, Ct));
    }

    /// <summary>Stores one event that matched no subscription when it arrived.</summary>
    private async Task<Guid> StoreAsync(string tenant, string type = "github.pull_request.opened", Func<InboxEvent, InboxEvent>? change = null)
    {
        var inboxEvent = NewEvent() with { Type = type };
        inboxEvent = change?.Invoke(inboxEvent) ?? inboxEvent;
        (await CreateInboxStoreFor(tenant).AcceptAsync(inboxEvent, [], Ct)).ShouldBe(AcceptResult.Accepted);
        return inboxEvent.Id;
    }

    private async Task<Guid> SubscribeAsync(string tenant, Func<Subscription, Subscription>? change = null)
    {
        var subscription = change?.Invoke(NewSubscription()) ?? NewSubscription();
        await CreateSubscriptionStore(tenant).CreateAsync(subscription, Ct);
        return subscription.Id;
    }
}
