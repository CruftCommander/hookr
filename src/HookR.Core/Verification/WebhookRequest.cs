namespace HookR.Core.Verification;

/// <summary>
/// The parts of an inbound HTTP request that a verifier may read. The body is the raw bytes as received:
/// a verifier never decodes it as text, because providers sign bytes.
/// </summary>
/// <param name="Body">The raw request body.</param>
/// <param name="Headers">
/// Request headers. The caller builds this with <see cref="StringComparer.OrdinalIgnoreCase"/>, because
/// HTTP header names are case-insensitive. A header sent more than once is joined with commas, as HTTP allows.
/// </param>
/// <param name="RequestUri">The full request URI, for schemes that sign it; otherwise null.</param>
public sealed record WebhookRequest(
    ReadOnlyMemory<byte> Body,
    IReadOnlyDictionary<string, string> Headers,
    Uri? RequestUri);
