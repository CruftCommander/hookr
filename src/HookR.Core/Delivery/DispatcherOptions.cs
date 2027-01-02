namespace HookR.Core.Delivery;

/// <summary>How the dispatcher claims and attempts deliveries. Bound from <c>HookR:Dispatcher</c>.</summary>
public sealed class DispatcherOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "HookR:Dispatcher";

    /// <summary>How much longer than the attempt timeout a lease must be, so an attempt always ends inside its lease.</summary>
    public static readonly TimeSpan MinimumLeaseMargin = TimeSpan.FromSeconds(30);

    /// <summary>The most rows one claim takes. Their attempts run concurrently, so each finishes inside its lease.</summary>
    public int BatchSize { get; set; } = 20;

    /// <summary>How long a claim holds a row, on the database clock.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>The per-attempt timeout (Polly). An attempt that runs longer fails with the code <c>timeout</c>.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The retry policy every delivery uses until subscriptions carry their own (M5).</summary>
    public RetryPolicy Retry { get; set; } = new();

    /// <summary>
    /// The most deliveries one destination may have in flight across every dispatcher (the bulkhead, card M4-05), unless
    /// its <c>destination_health.max_concurrency</c> sets its own.
    /// </summary>
    public int MaxConcurrencyPerDestination { get; set; } = 10;

    /// <summary>When a destination's circuit opens and how it recovers (card M4-04).</summary>
    public CircuitOptions Circuit { get; set; } = new();

    /// <summary>How long the dispatcher waits after a claim that found nothing.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How often rows that no claim will take are checked against their maximum age (card P-08).</summary>
    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Every problem with these settings, worded for an operator; empty when they are valid.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (BatchSize <= 0)
        {
            errors.Add($"{SectionName}:BatchSize must be at least 1.");
        }

        if (MaxConcurrencyPerDestination <= 0)
        {
            errors.Add($"{SectionName}:MaxConcurrencyPerDestination must be at least 1.");
        }

        foreach (var (name, value) in new[]
        {
            (nameof(Lease), Lease), (nameof(AttemptTimeout), AttemptTimeout), (nameof(PollInterval), PollInterval), (nameof(SweepInterval), SweepInterval),
        })
        {
            if (value <= TimeSpan.Zero)
            {
                errors.Add($"{SectionName}:{name} must be greater than zero.");
            }
        }

        if (Lease < AttemptTimeout + MinimumLeaseMargin)
        {
            errors.Add(
                $"{SectionName}:Lease ({Lease}) must be at least AttemptTimeout ({AttemptTimeout}) plus {MinimumLeaseMargin.TotalSeconds:0} seconds, " +
                "so an attempt always ends before its lease does.");
        }

        errors.AddRange(Retry.Validate($"{SectionName}:{nameof(Retry)}"));
        errors.AddRange(Circuit.Validate($"{SectionName}:{nameof(Circuit)}"));
        return errors;
    }
}
