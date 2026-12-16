using HookR.Core.Delivery;

namespace HookR.Storage.SqlServer.Entities;

/// <summary>
/// The <c>outbox_deliveries</c> row. <see cref="NextAttemptAt"/>, <see cref="CreatedAt"/>, and
/// <see cref="UpdatedAt"/> default to the database clock, so a new row leaves them unset.
/// </summary>
internal sealed class OutboxDeliveryRow
{
    public Guid Id { get; set; }

    public string TenantId { get; set; } = string.Empty;

    public Guid InboxEventId { get; set; }

    public Guid SubscriptionId { get; set; }

    public DeliveryState State { get; set; }

    public int AttemptCount { get; set; }

    public DateTimeOffset NextAttemptAt { get; set; }

    public DateTimeOffset? LeaseExpiresAt { get; set; }

    public Guid? ClaimToken { get; set; }

    public string IdempotencyKey { get; set; } = string.Empty;

    public Guid? ReplayId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? RequeuedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public string? LastErrorCode { get; set; }
}
