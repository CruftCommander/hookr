using HookR.Core.Delivery;

namespace HookR.Storage.SqlServer.Entities;

/// <summary>
/// The <c>destination_health</c> row: one destination's circuit breaker (card M4-04). The stores read and write it in
/// raw SQL; this class exists so the migration and model snapshot describe the table.
/// </summary>
internal sealed class DestinationHealthRow
{
    public string TenantId { get; set; } = string.Empty;

    public string DestinationKey { get; set; } = string.Empty;

    public CircuitState CircuitState { get; set; }

    public DateTimeOffset? OpenUntil { get; set; }

    public long Generation { get; set; }

    public DateTimeOffset? ProbeLeaseExpiresAt { get; set; }

    public DateTimeOffset WindowStartedAt { get; set; }

    public int WindowSuccesses { get; set; }

    public int WindowFailures { get; set; }

    public int? MaxConcurrency { get; set; }
}
