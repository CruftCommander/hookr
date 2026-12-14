namespace HookR.Core.Storage;

/// <summary>
/// Records webhooks refused because their body holds a card number (plan, Compliance). A rejection holds no payload and
/// no digits, masked or not, and it is outside the deduplication index, so a resend after a field-path exclusion is
/// accepted as new.
/// </summary>
public interface ICardDataRejectionStore
{
    /// <summary>Writes one rejection row for the current tenant.</summary>
    /// <param name="rejection">The rejection.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task RecordAsync(CardDataRejection rejection, CancellationToken cancellationToken);
}

/// <summary>One refused webhook, as stored in <c>card_data_rejections</c>.</summary>
/// <param name="Id">A version 7 GUID.</param>
/// <param name="Source">The configured source name.</param>
/// <param name="EventId">The provider's event id when the request carries one; otherwise null.</param>
/// <param name="DedupKey">The dedup key the event would have had, so support can find the provider's resend.</param>
/// <param name="MatchedFieldPath">JSON path of the first match, for example <c>$.order.note</c>.</param>
/// <param name="ReasonCode">Why it was refused, for example <c>card_number</c>.</param>
/// <param name="RejectedAt">When HookR refused it.</param>
public sealed record CardDataRejection(
    Guid Id,
    string Source,
    string? EventId,
    string DedupKey,
    string MatchedFieldPath,
    string ReasonCode,
    DateTimeOffset RejectedAt);
