namespace HookR.Storage.SqlServer.Entities;

/// <summary>The <c>subject_keys</c> row: one erasure-index entry. It holds an HMAC, never the subject key itself.</summary>
internal sealed class SubjectKeyRow
{
    public Guid Id { get; set; }

    public string TenantId { get; set; } = string.Empty;

    public Guid InboxEventId { get; set; }

    public byte[] KeyHmac { get; set; } = [];

    public int KeyVersion { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
