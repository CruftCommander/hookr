using HookR.Core.Verification;

namespace HookR.Core.Envelope;

/// <summary>
/// Reads the provider's event type and event time from a verified request. One implementation per verifier scheme. A
/// reader never fails: what it cannot find is null, and the envelope falls back to defaults.
/// </summary>
public interface IEventMetadataReader
{
    /// <summary>Returns what the request says about its event.</summary>
    /// <param name="request">The verified request.</param>
    EventMetadata Read(WebhookRequest request);
}
