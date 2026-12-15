using System.Globalization;

namespace HookR.Core.Delivery;

/// <summary>
/// Retry timing: exponential backoff with full jitter, a destination's <c>Retry-After</c>, and the attempt and age
/// limits that dead-letter a row (card M4-03). Pure: the caller supplies the clock reading and the random source, so a
/// seeded <see cref="Random"/> makes the schedule repeatable in tests.
/// </summary>
public static class RetrySchedule
{
    /// <summary>
    /// The delay after failed attempt <paramref name="attempt"/> (1 for the first): a uniform draw from zero to
    /// <c>min(MaxDelay, BaseDelay * Factor^(attempt - 1))</c>, so retries from many rows spread out instead of
    /// arriving together.
    /// </summary>
    public static TimeSpan Backoff(RetryPolicy policy, int attempt, Random random)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(random);
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);

        // Computed in double and capped before converting, so a large attempt number cannot overflow a TimeSpan.
        var ceilingTicks = Math.Min(policy.MaxDelay.Ticks, policy.BaseDelay.Ticks * Math.Pow(policy.Factor, attempt - 1));
        return TimeSpan.FromTicks((long)(random.NextDouble() * ceilingTicks));
    }

    /// <summary>A destination's requested delay, capped at the policy's maximum delay; never negative.</summary>
    public static TimeSpan Cap(RetryPolicy policy, TimeSpan requested)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return requested < TimeSpan.Zero ? TimeSpan.Zero : requested > policy.MaxDelay ? policy.MaxDelay : requested;
    }

    /// <summary>Whether a row written at <paramref name="createdAt"/> is past the policy's maximum age at <paramref name="now"/>.</summary>
    public static bool IsPastMaxAge(RetryPolicy policy, DateTimeOffset createdAt, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return now - createdAt > policy.MaxAge;
    }

    /// <summary>
    /// Reads <c>Retry-After</c> on a <c>429</c> or <c>503</c> response, in either form RFC 9110 allows: delay seconds
    /// or an HTTP date. Returns null for any other status, a missing or unreadable value, and a date that has passed
    /// (which means "retry now", handled by the normal backoff). Sinks call this; the dispatcher caps the result.
    /// </summary>
    public static TimeSpan? ParseRetryAfter(int statusCode, string? headerValue, DateTimeOffset now)
    {
        if (statusCode is not (429 or 503) || string.IsNullOrWhiteSpace(headerValue))
        {
            return null;
        }

        var value = headerValue.Trim();
        if (value.All(char.IsAsciiDigit))
        {
            return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds <= int.MaxValue
                ? TimeSpan.FromSeconds(seconds)
                : null;
        }

        return DateTimeOffset.TryParseExact(value, "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) && date > now
            ? date - now
            : null;
    }
}
