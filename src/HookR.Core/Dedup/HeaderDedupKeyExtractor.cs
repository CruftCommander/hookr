using HookR.Core.Verification;

namespace HookR.Core.Dedup;

/// <summary>Takes the primary key from a request header, such as a provider's delivery id.</summary>
public abstract class HeaderDedupKeyExtractor : IDedupKeyExtractor
{
    private readonly string _headerName;
    private readonly bool _bodyHashIsSecondKey;

    /// <summary>Creates the extractor.</summary>
    /// <param name="headerName">The header that carries the provider id.</param>
    /// <param name="bodyHashIsSecondKey">
    /// True when the provider's signature does not cover the header, so the body hash must also be unique.
    /// </param>
    protected HeaderDedupKeyExtractor(string headerName, bool bodyHashIsSecondKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(headerName);
        _headerName = headerName;
        _bodyHashIsSecondKey = bodyHashIsSecondKey;
    }

    /// <inheritdoc />
    public DedupKeys Extract(WebhookRequest request, ReadOnlySpan<byte> bodySha256)
    {
        ArgumentNullException.ThrowIfNull(request);
        var bodyHash = DedupKeys.BodyHash(bodySha256);
        request.Headers.TryGetValue(_headerName, out var id);
        return new DedupKeys(
            DedupKeys.IsUsable(id) ? id! : bodyHash,
            _bodyHashIsSecondKey ? bodyHash : null);
    }
}
