namespace HookR.Verifiers;

/// <summary>Settings for <see cref="StripeVerifier"/>.</summary>
public sealed class StripeVerifierOptions
{
    /// <summary>The default tolerance, which matches Stripe's own libraries.</summary>
    public static readonly TimeSpan DefaultTolerance = SignedTimestamp.DefaultTolerance;

    /// <summary>
    /// How far the signed timestamp may be from now, in either direction, before the request is rejected as a
    /// possible replay. Must be positive; <see cref="StripeVerifier"/> refuses to start otherwise.
    /// </summary>
    public TimeSpan Tolerance { get; set; } = DefaultTolerance;
}
