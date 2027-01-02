using System.Security.Cryptography;
using HookR.Core.Delivery;
using HookR.Core.Erasure;
using HookR.Core.Storage;
using Shouldly;

namespace HookR.Storage.Tests;

/// <summary>
/// The storage behavior every provider must show. Each provider's test class supplies the store and a way to count
/// rows; no test here may change or be skipped for one provider (card M3-03).
/// </summary>
public abstract partial class StorageContractTests
{
    protected const string TenantId = "contract-tenant";

    private static readonly DateTimeOffset ReceivedAt = new(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);

    /// <summary>A store for <see cref="TenantId"/>; when asked, it fails every outbox insert after the inbox insert.</summary>
    protected abstract IInboxStore CreateInboxStore(bool failOutboxInsert = false);

    protected abstract Task<int> CountInboxRowsAsync(Guid inboxEventId);

    protected abstract Task<IReadOnlyList<OutboxDelivery>> ReadOutboxRowsAsync(Guid inboxEventId);

    protected abstract ICardDataRejectionStore CreateRejectionStore();

    protected abstract Task<IReadOnlyList<(byte[] Hmac, int KeyVersion)>> ReadSubjectKeysAsync(Guid inboxEventId);

    protected abstract Task<CardDataRejection?> ReadRejectionAsync(Guid id);

    [Fact]
    public async Task Accept_writes_one_erasure_index_row_per_subject_key_with_the_event()
    {
        var first = RandomNumberGenerator.GetBytes(32);
        var second = RandomNumberGenerator.GetBytes(32);
        var inboxEvent = NewEvent() with { SubjectKeys = [new SubjectKey(first, 1), new SubjectKey(second, 2)] };

        (await CreateInboxStore().AcceptAsync(inboxEvent, [], CancellationToken.None)).ShouldBe(AcceptResult.Accepted);

        var rows = await ReadSubjectKeysAsync(inboxEvent.Id);
        rows.Select(r => (Convert.ToHexString(r.Hmac), r.KeyVersion)).Order()
            .ShouldBe(new[] { (Convert.ToHexString(first), 1), (Convert.ToHexString(second), 2) }.Order());
    }

    [Fact]
    public async Task A_duplicate_writes_no_erasure_index_rows()
    {
        var store = CreateInboxStore();
        var first = NewEvent();
        await store.AcceptAsync(first, [], CancellationToken.None);
        var repeat = NewEvent() with { DedupKey = first.DedupKey, SubjectKeys = [new SubjectKey(RandomNumberGenerator.GetBytes(32), 1)] };

        (await store.AcceptAsync(repeat, [], CancellationToken.None)).ShouldBe(AcceptResult.Duplicate);

        (await ReadSubjectKeysAsync(repeat.Id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_failure_after_the_inbox_insert_leaves_no_erasure_index_rows()
    {
        var subscriptions = await NewSubscriptionsAsync(TenantId, 1);
        var inboxEvent = NewEvent() with { SubjectKeys = [new SubjectKey(RandomNumberGenerator.GetBytes(32), 1)] };

        await Should.ThrowAsync<Exception>(() => CreateInboxStore(failOutboxInsert: true).AcceptAsync(inboxEvent, subscriptions, CancellationToken.None));

        (await ReadSubjectKeysAsync(inboxEvent.Id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Record_writes_one_card_data_rejection()
    {
        var rejection = new CardDataRejection(Guid.CreateVersion7(), "stripe", "evt_1", "evt_1", "$.data.object.note", "card_number", ReceivedAt);

        await CreateRejectionStore().RecordAsync(rejection, CancellationToken.None);

        (await ReadRejectionAsync(rejection.Id)).ShouldBe(rejection);
        await Should.ThrowAsync<ArgumentNullException>(() => CreateRejectionStore().RecordAsync(null!, CancellationToken.None));
    }

    [Fact]
    public async Task Accept_writes_the_inbox_row_and_one_pending_outbox_row_per_subscription()
    {
        var inboxEvent = NewEvent();
        var subscriptions = await NewSubscriptionsAsync(TenantId, 3);

        var result = await CreateInboxStore().AcceptAsync(inboxEvent, subscriptions, CancellationToken.None);

        result.ShouldBe(AcceptResult.Accepted);
        (await CountInboxRowsAsync(inboxEvent.Id)).ShouldBe(1);
        var deliveries = await ReadOutboxRowsAsync(inboxEvent.Id);
        deliveries.Select(d => d.SubscriptionId).ShouldBe(subscriptions, ignoreOrder: true);
        deliveries.ShouldAllBe(d =>
            d.State == DeliveryState.Pending
            && d.AttemptCount == 0
            && d.LeaseExpiresAt == null
            && d.ClaimToken == null
            && d.ReplayId == null
            && d.LastErrorCode == null
            && d.IdempotencyKey == inboxEvent.Id.ToString());
    }

    [Fact]
    public async Task Accept_with_no_matching_subscription_still_stores_the_event()
    {
        var inboxEvent = NewEvent();

        (await CreateInboxStore().AcceptAsync(inboxEvent, [], CancellationToken.None)).ShouldBe(AcceptResult.Accepted);

        (await CountInboxRowsAsync(inboxEvent.Id)).ShouldBe(1);
        (await ReadOutboxRowsAsync(inboxEvent.Id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_second_accept_with_the_same_dedup_key_returns_Duplicate_and_writes_nothing()
    {
        var store = CreateInboxStore();
        var first = NewEvent();
        var subscriptions = await NewSubscriptionsAsync(TenantId, 1);
        await store.AcceptAsync(first, subscriptions, CancellationToken.None);
        var repeat = NewEvent() with { DedupKey = first.DedupKey };

        var result = await store.AcceptAsync(repeat, subscriptions, CancellationToken.None);

        result.ShouldBe(AcceptResult.Duplicate);
        (await CountInboxRowsAsync(repeat.Id)).ShouldBe(0);
        (await ReadOutboxRowsAsync(repeat.Id)).ShouldBeEmpty();
        (await ReadOutboxRowsAsync(first.Id)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_second_accept_with_the_same_secondary_key_returns_Duplicate_and_writes_nothing()
    {
        var store = CreateInboxStore();
        var first = NewEvent() with { SecondaryDedupKey = "sha256:" + Guid.NewGuid().ToString("N") };
        await store.AcceptAsync(first, [], CancellationToken.None);
        var resent = NewEvent() with { SecondaryDedupKey = first.SecondaryDedupKey };

        var result = await store.AcceptAsync(resent, await NewSubscriptionsAsync(TenantId, 1), CancellationToken.None);

        result.ShouldBe(AcceptResult.Duplicate);
        (await CountInboxRowsAsync(resent.Id)).ShouldBe(0);
        (await ReadOutboxRowsAsync(resent.Id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Events_without_a_secondary_key_do_not_clash_on_it()
    {
        var store = CreateInboxStore();
        var first = NewEvent();
        var second = NewEvent();

        (await store.AcceptAsync(first, [], CancellationToken.None)).ShouldBe(AcceptResult.Accepted);
        (await store.AcceptAsync(second, [], CancellationToken.None)).ShouldBe(AcceptResult.Accepted);
        first.SecondaryDedupKey.ShouldBeNull();
    }

    [Fact]
    public async Task The_same_dedup_key_from_another_source_is_a_different_event()
    {
        var store = CreateInboxStore();
        var first = NewEvent();
        await store.AcceptAsync(first, [], CancellationToken.None);

        var other = NewEvent() with { DedupKey = first.DedupKey, Source = "stripe" };

        (await store.AcceptAsync(other, [], CancellationToken.None)).ShouldBe(AcceptResult.Accepted);
    }

    [Fact]
    public async Task A_failure_after_the_inbox_insert_leaves_no_rows()
    {
        var inboxEvent = NewEvent();
        var subscriptions = await NewSubscriptionsAsync(TenantId, 1);

        await Should.ThrowAsync<Exception>(
            () => CreateInboxStore(failOutboxInsert: true).AcceptAsync(inboxEvent, subscriptions, CancellationToken.None));

        (await CountInboxRowsAsync(inboxEvent.Id)).ShouldBe(0);
        (await ReadOutboxRowsAsync(inboxEvent.Id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Reusing_an_event_id_with_a_new_dedup_key_fails_instead_of_reporting_a_duplicate()
    {
        var store = CreateInboxStore();
        var first = NewEvent();
        await store.AcceptAsync(first, [], CancellationToken.None);

        // A primary-key clash is a bug in the caller, not a provider retry, so it must surface.
        await Should.ThrowAsync<Exception>(
            () => store.AcceptAsync(first with { DedupKey = "another-delivery" }, [], CancellationToken.None));
    }

    [Fact]
    public async Task A_value_too_long_for_its_column_fails_and_stores_nothing()
    {
        var inboxEvent = NewEvent() with { Source = new string('s', 101) };

        await Should.ThrowAsync<Exception>(() => CreateInboxStore().AcceptAsync(inboxEvent, [], CancellationToken.None));

        (await CountInboxRowsAsync(inboxEvent.Id)).ShouldBe(0);
    }

    [Fact]
    public async Task Accept_rejects_null_arguments()
    {
        var store = CreateInboxStore();

        await Should.ThrowAsync<ArgumentNullException>(() => store.AcceptAsync(null!, [], CancellationToken.None));
        await Should.ThrowAsync<ArgumentNullException>(() => store.AcceptAsync(NewEvent(), null!, CancellationToken.None));
    }

    protected internal static InboxEvent NewEvent()
    {
        byte[] payload = "{\"action\":\"opened\"}"u8.ToArray();
        return new InboxEvent(
            Guid.CreateVersion7(ReceivedAt),
            Source: "github",
            DedupKey: Guid.NewGuid().ToString(),
            BodySha256: SHA256.HashData(payload),
            ReceivedAt: ReceivedAt,
            EnvelopeVersion: 1,
            Type: "github.pull_request.opened",
            Subject: null,
            Time: ReceivedAt,
            DataContentType: "application/json",
            Extensions: new Dictionary<string, string>(),
            Payload: payload);
    }
}
