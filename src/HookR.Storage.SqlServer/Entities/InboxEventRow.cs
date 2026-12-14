namespace HookR.Storage.SqlServer.Entities;

/// <summary>The <c>inbox_events</c> row. Column meanings are in docs/schema.md.</summary>
internal sealed class InboxEventRow
{
    public Guid Id { get; set; }

    public string TenantId { get; set; } = string.Empty;

    public string Source { get; set; } = string.Empty;

    public string DedupKey { get; set; } = string.Empty;

    public string? SecondaryDedupKey { get; set; }

    public byte[] BodySha256 { get; set; } = [];

    public DateTimeOffset ReceivedAt { get; set; }

    public int EnvelopeVersion { get; set; }

    public string CeType { get; set; } = string.Empty;

    public string? CeSubject { get; set; }

    public DateTimeOffset CeTime { get; set; }

    public string CeDataContentType { get; set; } = string.Empty;

    public string CeExtensions { get; set; } = "{}";

    public byte[] Payload { get; set; } = [];
}
