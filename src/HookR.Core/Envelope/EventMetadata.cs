namespace HookR.Core.Envelope;

/// <summary>What a provider says about its own event, read from a verified request.</summary>
/// <param name="ProviderType">
/// The provider's event type, for example <c>pull_request.opened</c> or <c>invoice.paid</c>; null when the request
/// names none.
/// </param>
/// <param name="ProviderTime">When the provider says the event happened; null when it sends no time.</param>
public sealed record EventMetadata(string? ProviderType, DateTimeOffset? ProviderTime)
{
    /// <summary>Metadata for a request that names neither a type nor a time.</summary>
    public static EventMetadata Empty { get; } = new(null, null);
}
