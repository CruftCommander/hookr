namespace HookR.Core.Storage;

/// <summary>
/// One accepted webhook as stored in <c>inbox_events</c>: its CloudEvents 1.0 attributes and the raw body, byte for
/// byte. The tenant id is not here: the store takes it from <see cref="ITenantDatabaseResolver"/>, so a caller can
/// never write a row for another tenant.
/// </summary>
/// <param name="Id">HookR's id for the event, a version 7 GUID; also the CloudEvents <c>id</c>.</param>
/// <param name="Source">The configured source name from <c>POST /hooks/{source}</c>, for example <c>github</c>.</param>
/// <param name="DedupKey">The primary dedup key: the provider's event id, for example the <c>X-GitHub-Delivery</c> header.</param>
/// <param name="BodySha256">
/// The SHA-256 of the body, always stored. A source that opts into the body-hash fallback uses it as its dedup key.
/// </param>
/// <param name="ReceivedAt">When HookR accepted the request.</param>
/// <param name="EnvelopeVersion">The envelope schema version this row was written with, so an old event still replays.</param>
/// <param name="Type">The CloudEvents <c>type</c>, for example <c>github.pull_request.opened</c>.</param>
/// <param name="Subject">The CloudEvents <c>subject</c>, when the provider names one.</param>
/// <param name="Time">The CloudEvents <c>time</c>: the provider's event time when it sends one, otherwise <paramref name="ReceivedAt"/>.</param>
/// <param name="DataContentType">The CloudEvents <c>datacontenttype</c>, the request's media type.</param>
/// <param name="Extensions">CloudEvents extension attributes, such as <c>traceparent</c>.</param>
/// <param name="Payload">The raw request body, never transformed.</param>
public sealed record InboxEvent(
    Guid Id,
    string Source,
    string DedupKey,
    ReadOnlyMemory<byte> BodySha256,
    DateTimeOffset ReceivedAt,
    int EnvelopeVersion,
    string Type,
    string? Subject,
    DateTimeOffset Time,
    string DataContentType,
    IReadOnlyDictionary<string, string> Extensions,
    ReadOnlyMemory<byte> Payload)
{
    /// <summary>
    /// A second dedup key, unique like <see cref="DedupKey"/>: the body hash for a provider whose signature does not
    /// cover its event id (see <see cref="Dedup.DedupKeys.Secondary"/>). Null for every other source.
    /// </summary>
    public string? SecondaryDedupKey { get; init; }

    /// <summary>
    /// The event's subject keys for the erasure index, as HMACs (<see cref="Erasure.SubjectKey"/>). The store writes
    /// them in the same transaction as the event. Empty when the source configures no subject key paths.
    /// </summary>
    public IReadOnlyList<Erasure.SubjectKey> SubjectKeys { get; init; } = [];
}
