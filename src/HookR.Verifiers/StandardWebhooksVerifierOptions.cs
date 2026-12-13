namespace HookR.Verifiers;

/// <summary>Settings for <see cref="StandardWebhooksVerifier"/>.</summary>
public sealed class StandardWebhooksVerifierOptions
{
    /// <summary>
    /// How far <c>webhook-timestamp</c> may be from now, in either direction, before the request is rejected as a
    /// possible replay. Defaults to five minutes. Must be positive; <see cref="StandardWebhooksVerifier"/> refuses to
    /// start otherwise.
    /// </summary>
    public TimeSpan Tolerance { get; set; } = SignedTimestamp.DefaultTolerance;
}
