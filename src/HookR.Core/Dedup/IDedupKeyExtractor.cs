using HookR.Core.Verification;

namespace HookR.Core.Dedup;

/// <summary>
/// Reads an event's dedup keys from a verified request. One implementation per verifier scheme. An extractor never
/// fails: when the provider id is missing or unusable, the primary key is the body hash.
/// </summary>
public interface IDedupKeyExtractor
{
    /// <summary>Returns the request's dedup keys.</summary>
    /// <param name="request">The verified request.</param>
    /// <param name="bodySha256">The SHA-256 of <see cref="WebhookRequest.Body"/>, which the caller has already computed.</param>
    DedupKeys Extract(WebhookRequest request, ReadOnlySpan<byte> bodySha256);
}
