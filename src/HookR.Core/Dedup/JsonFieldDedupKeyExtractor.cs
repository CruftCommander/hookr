using HookR.Core.Verification;

namespace HookR.Core.Dedup;

/// <summary>
/// Takes the primary key from a field of a JSON body. The body is signed, so the id cannot change without breaking the
/// signature, and no second key is needed.
/// </summary>
public abstract class JsonFieldDedupKeyExtractor : IDedupKeyExtractor
{
    private readonly JsonFieldPath _path;

    /// <summary>Creates the extractor.</summary>
    /// <param name="path">The field that carries the provider id.</param>
    protected JsonFieldDedupKeyExtractor(JsonFieldPath path)
    {
        ArgumentNullException.ThrowIfNull(path);
        _path = path;
    }

    /// <inheritdoc />
    public DedupKeys Extract(WebhookRequest request, ReadOnlySpan<byte> bodySha256)
    {
        ArgumentNullException.ThrowIfNull(request);
        var bodyHash = DedupKeys.BodyHash(bodySha256);
        var id = _path.ReadScalar(request.Body);
        return new DedupKeys(DedupKeys.IsUsable(id) ? id! : bodyHash, null);
    }

    /// <summary>Parses a path that is known to be valid.</summary>
    protected static JsonFieldPath Path(string text) =>
        JsonFieldPath.TryParse(text, out var path) ? path! : throw new ArgumentException($"'{text}' is not a valid JSON field path.", nameof(text));
}
