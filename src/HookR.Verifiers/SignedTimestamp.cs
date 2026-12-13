using System.Globalization;
using HookR.Core.Verification;

namespace HookR.Verifiers;

/// <summary>
/// Replay protection shared by every scheme that signs a timestamp (Stripe, Slack, Standard Webhooks): parse the
/// provider's Unix timestamp, and reject a verified request whose timestamp is too far from now in either direction.
/// One copy of these rules, so the schemes cannot drift apart.
/// </summary>
public static class SignedTimestamp
{
    /// <summary>The default tolerance, five minutes, which every built-in provider documents.</summary>
    public static readonly TimeSpan DefaultTolerance = TimeSpan.FromSeconds(300);

    private static readonly long MaxUnixSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    /// <summary>
    /// Parses a Unix time in whole seconds: ASCII digits only, no sign, no decimal point, no spaces, and no later than
    /// the last date <see cref="DateTimeOffset"/> can hold. Returns false, never throws, for anything else.
    /// </summary>
    /// <param name="text">The timestamp text from the request.</param>
    /// <param name="signedAt">The parsed time, or <see cref="DateTimeOffset.MinValue"/> when parsing fails.</param>
    public static bool TryParseUnixSeconds(ReadOnlySpan<char> text, out DateTimeOffset signedAt)
    {
        signedAt = DateTimeOffset.MinValue;
        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds > MaxUnixSeconds)
        {
            return false;
        }

        signedAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
        return true;
    }

    /// <summary>
    /// Applies the tolerance to a result from <see cref="HmacSignature.MatchSecret"/>. A failed result passes through
    /// unchanged, so the signature is always judged before the time: a tolerance failure therefore concerns a timestamp
    /// the provider really signed. A valid result whose <see cref="VerificationResult.SignedAt"/> is more than
    /// <paramref name="tolerance"/> from <paramref name="now"/>, before or after, becomes
    /// <see cref="VerificationFailure.TimestampOutsideTolerance"/>. Exactly <paramref name="tolerance"/> away is accepted.
    /// </summary>
    /// <param name="result">The result of matching the signature.</param>
    /// <param name="now">The current time, from the verifier's <see cref="TimeProvider"/>.</param>
    /// <param name="tolerance">The allowed distance from now.</param>
    /// <exception cref="ArgumentException">A valid result carries no signed time.</exception>
    public static VerificationResult ApplyTolerance(VerificationResult result, DateTimeOffset now, TimeSpan tolerance)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!result.IsValid)
        {
            return result;
        }

        if (result.SignedAt is not { } signedAt)
        {
            throw new ArgumentException("A timestamped scheme must put the signed time on the result.", nameof(result));
        }

        return (now - signedAt).Duration() > tolerance
            ? VerificationResult.Failed(VerificationFailure.TimestampOutsideTolerance, signedAt)
            : result;
    }

    /// <summary>Throws when <paramref name="tolerance"/> is zero or negative, so a bad setting fails at startup.</summary>
    /// <param name="tolerance">The configured tolerance.</param>
    /// <param name="paramName">The name of the options argument, for the exception.</param>
    /// <exception cref="ArgumentOutOfRangeException">The tolerance is zero or negative.</exception>
    public static void ThrowIfNotPositive(TimeSpan tolerance, string paramName) =>
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(tolerance, TimeSpan.Zero, paramName);
}
