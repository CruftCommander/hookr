namespace HookR.Core.Delivery;

/// <summary>
/// How a subscription retries failed deliveries (card M4-03, plan Request flow steps 5-7). Until subscriptions arrive
/// (M5), every delivery uses the dispatcher's default policy, bound from <c>HookR:Dispatcher:Retry</c>.
/// </summary>
public sealed class RetryPolicy
{
    /// <summary>The delay ceiling for the first retry, before jitter.</summary>
    public TimeSpan BaseDelay { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How much the ceiling grows after each failed attempt.</summary>
    public double Factor { get; set; } = 2.0;

    /// <summary>The longest delay, for backoff and for a destination's <c>Retry-After</c> alike.</summary>
    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Attempts before the row dead-letters, counting the first.</summary>
    public int MaxAttempts { get; set; } = 10;

    /// <summary>How long after the row was written it dead-letters at its next check, whatever its attempts.</summary>
    public TimeSpan MaxAge { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Every problem with this policy, each prefixed with <paramref name="section"/>; empty when valid.</summary>
    public IReadOnlyList<string> Validate(string section)
    {
        var errors = new List<string>();
        if (BaseDelay <= TimeSpan.Zero)
        {
            errors.Add($"{section}:BaseDelay must be greater than zero.");
        }

        if (!(Factor >= 1.0) || double.IsInfinity(Factor))
        {
            errors.Add($"{section}:Factor must be a finite number of at least 1.");
        }

        if (MaxDelay < BaseDelay)
        {
            errors.Add($"{section}:MaxDelay must be at least BaseDelay.");
        }

        if (MaxAttempts < 1)
        {
            errors.Add($"{section}:MaxAttempts must be at least 1.");
        }

        if (MaxAge <= TimeSpan.Zero)
        {
            errors.Add($"{section}:MaxAge must be greater than zero.");
        }

        return errors;
    }
}
