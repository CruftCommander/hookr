using HookR.Core.Verification;

namespace HookR.Core.Dedup;

/// <summary>
/// Generic HMAC: the id from a configured header or a configured JSON field, or the body hash when neither is
/// configured. The host checks at startup that a configured header is covered by the signed template, so no second
/// key is needed.
/// </summary>
public sealed class GenericHmacDedupKeyExtractor : IDedupKeyExtractor
{
    private readonly IDedupKeyExtractor _inner;

    /// <summary>Creates the extractor. At most one of <paramref name="header"/> and <paramref name="jsonPath"/> may be set.</summary>
    /// <param name="header">The signed header that carries the provider id, or null.</param>
    /// <param name="jsonPath">The body field that carries the provider id, or null.</param>
    public GenericHmacDedupKeyExtractor(string? header, JsonFieldPath? jsonPath)
    {
        if (header is not null && jsonPath is not null)
        {
            throw new ArgumentException("Configure a dedup header or a dedup JSON path, not both.", nameof(jsonPath));
        }

        _inner = header is not null ? new Header(header)
            : jsonPath is not null ? new Field(jsonPath)
            : new BodyHashOnly();
    }

    /// <inheritdoc />
    public DedupKeys Extract(WebhookRequest request, ReadOnlySpan<byte> bodySha256) => _inner.Extract(request, bodySha256);

    private sealed class Header(string name) : HeaderDedupKeyExtractor(name, bodyHashIsSecondKey: false);

    private sealed class Field(JsonFieldPath path) : JsonFieldDedupKeyExtractor(path);

    private sealed class BodyHashOnly : IDedupKeyExtractor
    {
        public DedupKeys Extract(WebhookRequest request, ReadOnlySpan<byte> bodySha256) => new(DedupKeys.BodyHash(bodySha256), null);
    }
}
