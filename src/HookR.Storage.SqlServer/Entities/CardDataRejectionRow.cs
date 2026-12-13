namespace HookR.Storage.SqlServer.Entities;

/// <summary>The <c>card_data_rejections</c> row. It never holds the payload or the matched digits.</summary>
internal sealed class CardDataRejectionRow
{
    public Guid Id { get; set; }

    public string TenantId { get; set; } = string.Empty;

    public string Source { get; set; } = string.Empty;

    public string? EventId { get; set; }

    public string DedupKey { get; set; } = string.Empty;

    public string MatchedFieldPath { get; set; } = string.Empty;

    public string ReasonCode { get; set; } = string.Empty;

    public DateTimeOffset RejectedAt { get; set; }
}
