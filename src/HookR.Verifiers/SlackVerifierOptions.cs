namespace HookR.Verifiers;

/// <summary>Settings for <see cref="SlackVerifier"/>.</summary>
public sealed class SlackVerifierOptions
{
    /// <summary>The default tolerance, which matches Slack's guidance of five minutes.</summary>
    public static readonly TimeSpan DefaultTolerance = SignedTimestamp.DefaultTolerance;

    /// <summary>
    /// How far the signed timestamp may be from now, in either direction, before the request is rejected as a
    /// possible replay. Must be positive; <see cref="SlackVerifier"/> refuses to start otherwise.
    /// </summary>
    public TimeSpan Tolerance { get; set; } = DefaultTolerance;
}
