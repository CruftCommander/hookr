using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Envelope;
using HookR.Core.Routing;
using HookR.Core.Storage;
using Shouldly;

namespace HookR.Storage.Tests;

/// <summary>What one attempt sends, and where (card P-09; ADR 0008, decision 4), against both providers.</summary>
public abstract partial class StorageContractTests
{
    /// <summary>A content reader acting as <paramref name="tenantId"/>.</summary>
    protected abstract IDeliveryContentReader CreateContentReader(string tenantId);

    [Fact]
    public async Task Content_is_the_stored_event_with_the_deliverys_key_and_attempt()
    {
        var tenant = NewTenant();
        var subscription = NewSubscription() with
        {
            Destination = Destination("""{"url": "https://example.com/hooks?a=1"}"""),
            SigningSecretRefs = ["config:orders-2027", "config:orders-2026"],
        };
        await CreateSubscriptionStore(tenant).CreateAsync(subscription, Ct);

        // Bytes that are not text, so a payload that went through a string would come back changed.
        var inboxEvent = NewEvent() with
        {
            Subject = "orders/42",
            Extensions = new Dictionary<string, string> { [CloudEventEnvelope.TraceParentExtension] = "00-abc-def-01" },
            Payload = new byte[] { 0x00, 0xFF, 0x80, 0x0A },
            DataContentType = "application/octet-stream",
        };
        (await CreateInboxStoreFor(tenant).AcceptAsync(inboxEvent, [subscription.Id], Ct)).ShouldBe(AcceptResult.Accepted);
        var delivery = (await CreateOutboxStore(tenant).ClaimAsync(1, LongLease, NoCap, Ct)).Single();

        var message = (await CreateContentReader(tenant).ReadAsync(delivery with { IdempotencyKey = "replayed", AttemptCount = 3 }, Ct)).ShouldNotBeNull();

        message.IdempotencyKey.ShouldBe("replayed");
        message.Attempt.ShouldBe(3);
        message.Destination.Kind.ShouldBe("http");
        message.SigningSecretRefs.ShouldBe(["config:orders-2027", "config:orders-2026"]);
        JsonElement.DeepEquals(message.Destination.Settings, subscription.Destination.Settings).ShouldBeTrue();
        message.Envelope.ToJson().ShouldBe(CloudEventEnvelope.From(inboxEvent).ToJson());
        message.Envelope.Data.ToArray().ShouldBe(inboxEvent.Payload.ToArray());
        message.Envelope.Extensions.ShouldBe(inboxEvent.Extensions);
    }

    [Fact]
    public async Task A_changed_destination_is_what_the_next_read_returns()
    {
        var tenant = NewTenant();
        var (subscription, _) = await SeedDestinationAsync(tenant, 1);
        var delivery = (await CreateOutboxStore(tenant).ClaimAsync(1, LongLease, NoCap, Ct)).Single();
        var reader = CreateContentReader(tenant);
        (await reader.ReadAsync(delivery, Ct)).ShouldNotBeNull();

        await ChangeSubscriptionAsync(tenant, subscription, s => s with
        {
            Destination = new SubscriptionDestination("handler", JsonSerializer.SerializeToElement(new { name = "audit" })),
            SigningSecretRefs = ["config:audit"],
        });

        var after = (await reader.ReadAsync(delivery, Ct)).ShouldNotBeNull();
        after.Destination.Kind.ShouldBe("handler");
        after.Destination.Settings.GetProperty("name").GetString().ShouldBe("audit");
        after.SigningSecretRefs.ShouldBe(["config:audit"]);
    }

    [Fact]
    public async Task There_is_no_content_for_a_deleted_subscription_a_missing_event_or_another_tenant()
    {
        var tenant = NewTenant();
        var (subscription, _) = await SeedDestinationAsync(tenant, 1);
        var delivery = (await CreateOutboxStore(tenant).ClaimAsync(1, LongLease, NoCap, Ct)).Single();
        var reader = CreateContentReader(tenant);
        (await reader.ReadAsync(delivery, Ct)).ShouldNotBeNull();

        (await CreateContentReader(NewTenant()).ReadAsync(delivery, Ct)).ShouldBeNull("another tenant's rows are not visible");
        (await reader.ReadAsync(delivery with { InboxEventId = Guid.CreateVersion7() }, Ct)).ShouldBeNull();
        (await reader.ReadAsync(delivery with { SubscriptionId = Guid.CreateVersion7() }, Ct)).ShouldBeNull();

        (await CreateSubscriptionStore(tenant).DeleteAsync(subscription, Ct)).ShouldBeTrue();
        (await reader.ReadAsync(delivery, Ct)).ShouldBeNull();
        await Should.ThrowAsync<ArgumentNullException>(() => reader.ReadAsync(null!, Ct));
    }
}
