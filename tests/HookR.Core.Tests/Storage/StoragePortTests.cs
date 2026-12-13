using HookR.Core.Delivery;
using HookR.Core.Storage;
using Shouldly;

namespace HookR.Core.Tests.Storage;

public class StoragePortTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void DeliveryState_has_the_seven_states_the_state_machine_card_names() =>
        Enum.GetNames<DeliveryState>().ShouldBe(
            ["Pending", "Leased", "Delivered", "Retrying", "DeadLettered", "Cancelled", "Erased"]);

    [Fact]
    public void AcceptResult_is_Accepted_or_Duplicate() =>
        Enum.GetNames<AcceptResult>().ShouldBe(["Accepted", "Duplicate"]);

    [Fact]
    public void TenantDatabase_carries_a_connection_name_not_a_connection_string()
    {
        var tenant = new TenantDatabase("default", "hookr");

        tenant.ShouldBe(new TenantDatabase("default", "hookr"));
        tenant.DatabaseName.ShouldBe("hookr");
    }

    [Fact]
    public void InboxEvent_keeps_every_attribute_it_is_given()
    {
        var id = Guid.CreateVersion7(At);
        var extensions = new Dictionary<string, string> { ["traceparent"] = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" };
        byte[] payload = [1, 2, 3];
        byte[] hash = [9];

        var inboxEvent = new InboxEvent(id, "github", "delivery-1", hash, At, 1, "github.push", null, At, "application/json", extensions, payload);

        inboxEvent.Id.ShouldBe(id);
        inboxEvent.Source.ShouldBe("github");
        inboxEvent.DedupKey.ShouldBe("delivery-1");
        inboxEvent.BodySha256.ToArray().ShouldBe(hash);
        inboxEvent.EnvelopeVersion.ShouldBe(1);
        inboxEvent.Subject.ShouldBeNull();
        inboxEvent.Extensions["traceparent"].ShouldStartWith("00-");
        inboxEvent.Payload.ToArray().ShouldBe(payload);
        (inboxEvent with { Subject = "repo" }).Subject.ShouldBe("repo");
    }

    [Fact]
    public void OutboxDelivery_starts_unleased_and_records_a_lease_with_a_claim_token()
    {
        var pending = new OutboxDelivery(
            Guid.CreateVersion7(At), Guid.CreateVersion7(At), Guid.CreateVersion7(At), DeliveryState.Pending,
            AttemptCount: 0, NextAttemptAt: At, LeaseExpiresAt: null, ClaimToken: null, IdempotencyKey: "key",
            ReplayId: null, CreatedAt: At, LastErrorCode: null);

        var leased = pending with
        {
            State = DeliveryState.Leased,
            AttemptCount = 1,
            LeaseExpiresAt = At.AddMinutes(1),
            ClaimToken = Guid.CreateVersion7(At),
        };

        leased.ShouldNotBe(pending);
        leased.IdempotencyKey.ShouldBe(pending.IdempotencyKey);
        leased.ClaimToken.ShouldNotBeNull();
    }

    [Fact]
    public void DeliveryOutcome_holds_a_retry_delay_and_an_error_code()
    {
        var outcome = new DeliveryOutcome(DeliveryState.Retrying, TimeSpan.FromSeconds(30), "http_503");

        outcome.ShouldBe(new DeliveryOutcome(DeliveryState.Retrying, TimeSpan.FromSeconds(30), "http_503"));
        outcome.ShouldNotBe(outcome with { LastErrorCode = null });
    }
}
