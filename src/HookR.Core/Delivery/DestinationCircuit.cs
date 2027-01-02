using System.Security.Cryptography;
using System.Text;
using HookR.Core.Routing;

namespace HookR.Core.Delivery;

/// <summary>Where a destination's circuit stands.</summary>
public enum CircuitState
{
    /// <summary>Deliveries flow; outcomes count in the current window.</summary>
    Closed,

    /// <summary>Nothing is claimed for the destination until <see cref="DestinationHealth.OpenUntil"/>.</summary>
    Open,

    /// <summary>One probe delivery is in flight under a probe lease; its outcome closes or reopens the circuit.</summary>
    HalfOpen,
}

/// <summary>One <c>destination_health</c> row (docs/schema.md).</summary>
/// <param name="DestinationKey">What identifies the destination.</param>
/// <param name="State">The circuit state.</param>
/// <param name="OpenUntil">When an open circuit may admit a probe, on the database clock.</param>
/// <param name="Generation">Increments on every state change; an outcome counts only if it carries this value.</param>
/// <param name="ProbeLeaseExpiresAt">When a half-open probe's lease ends; other dispatchers skip the destination until then.</param>
/// <param name="WindowStartedAt">Start of the current outcome window.</param>
/// <param name="WindowSuccesses">Successes in the window.</param>
/// <param name="WindowFailures">Failures in the window.</param>
public sealed record DestinationHealth(
    string DestinationKey,
    CircuitState State,
    DateTimeOffset? OpenUntil,
    long Generation,
    DateTimeOffset? ProbeLeaseExpiresAt,
    DateTimeOffset WindowStartedAt,
    int WindowSuccesses,
    int WindowFailures)
{
    /// <summary>A destination seen for the first time: closed, generation 0, an empty window starting now.</summary>
    public static DestinationHealth New(string destinationKey, DateTimeOffset now) =>
        new(destinationKey, CircuitState.Closed, null, 0, null, now, 0, 0);
}

/// <summary>How a destination's circuit opens and recovers. Bound from <c>HookR:Dispatcher:Circuit</c>.</summary>
public sealed class CircuitOptions
{
    /// <summary>Failures inside one window that open the circuit.</summary>
    public int FailureThreshold { get; set; } = 5;

    /// <summary>How long one outcome window lasts before its counts reset.</summary>
    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How long an open circuit waits before it admits one probe.</summary>
    public TimeSpan OpenDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The longest spread of next attempt times given to rows released when the circuit closes.</summary>
    public TimeSpan ReleaseJitter { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Every problem with these settings, each prefixed with <paramref name="section"/>; empty when valid.</summary>
    public IReadOnlyList<string> Validate(string section)
    {
        var errors = new List<string>();
        if (FailureThreshold < 1)
        {
            errors.Add($"{section}:FailureThreshold must be at least 1.");
        }

        foreach (var (name, value) in new[] { (nameof(Window), Window), (nameof(OpenDuration), OpenDuration), (nameof(ReleaseJitter), ReleaseJitter) })
        {
            if (value <= TimeSpan.Zero)
            {
                errors.Add($"{section}:{name} must be greater than zero.");
            }
        }

        return errors;
    }
}

/// <summary>
/// The circuit breaker's rules (card M4-04, plan Request flow step 6), as pure functions over a
/// <see cref="DestinationHealth"/> row. The stores lock the row, apply one of these, and write the result, so every
/// dispatcher sees the same circuit. The time passed in is the database clock.
/// </summary>
public static class DestinationCircuit
{
    /// <summary>The longest key the <c>destination_key</c> columns hold.</summary>
    public const int MaxKeyLength = 500;

    /// <summary>
    /// The destination key to store for a subscription (card P-16): the key of its destination, so that subscriptions to
    /// one destination share its circuit and its cap, or else a key of its own. A key too long for the column is replaced
    /// by its SHA-256, which still tells two destinations apart.
    /// </summary>
    public static string KeyFor(Subscription subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        var key = subscription.Destination.Key ?? KeyFor(subscription.Id);
        return key.Length <= MaxKeyLength ? key : "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    /// <summary>The key of a subscription that shares its destination with no other: its id.</summary>
    public static string KeyFor(Guid subscriptionId) => subscriptionId.ToString("D");

    /// <summary>
    /// Applies one attempt's outcome. Returns the row unchanged when <paramref name="outcomeGeneration"/> is not the
    /// current generation, so a late report from before the circuit opened can neither close nor reopen it, and when
    /// the circuit is open (no attempt of the current generation can be running then).
    /// </summary>
    public static DestinationHealth ApplyOutcome(
        DestinationHealth health, long outcomeGeneration, bool succeeded, DateTimeOffset now, CircuitOptions options)
    {
        ArgumentNullException.ThrowIfNull(health);
        ArgumentNullException.ThrowIfNull(options);

        if (outcomeGeneration != health.Generation)
        {
            return health;
        }

        return health.State switch
        {
            CircuitState.Closed => CountInWindow(health, succeeded, now, options),
            CircuitState.HalfOpen when succeeded => Close(health, now),
            CircuitState.HalfOpen => Open(health, now, options),
            _ => health,
        };
    }

    /// <summary>
    /// Whether one dispatcher may take the half-open probe now: the circuit is open past its wait, or half-open with an
    /// expired probe lease (the probe's dispatcher died). The store takes it with a conditional update on the
    /// generation, so exactly one dispatcher wins.
    /// </summary>
    public static bool CanTakeProbe(DestinationHealth health, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(health);
        return health.State switch
        {
            // A missing time (a hand-edited row) admits a probe rather than holding the circuit open forever.
            CircuitState.Open => (health.OpenUntil ?? DateTimeOffset.MinValue) <= now,
            CircuitState.HalfOpen => (health.ProbeLeaseExpiresAt ?? DateTimeOffset.MinValue) <= now,
            _ => false,
        };
    }

    /// <summary>The row after a dispatcher takes the probe: half-open, a new generation, and a probe lease.</summary>
    public static DestinationHealth TakeProbe(DestinationHealth health, DateTimeOffset now, TimeSpan probeLease)
    {
        ArgumentNullException.ThrowIfNull(health);
        return health with
        {
            State = CircuitState.HalfOpen,
            Generation = health.Generation + 1,
            ProbeLeaseExpiresAt = now + probeLease,
            OpenUntil = null,
        };
    }

    /// <summary>
    /// Next attempt delays for rows released when the circuit closes: each a uniform draw up to the release jitter, so
    /// they do not all hit the recovered destination at once.
    /// </summary>
    public static IReadOnlyList<TimeSpan> ReleaseDelays(int count, CircuitOptions options, Random random)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(random);
        return [.. Enumerable.Range(0, count).Select(_ => TimeSpan.FromTicks((long)(random.NextDouble() * options.ReleaseJitter.Ticks)))];
    }

    private static DestinationHealth CountInWindow(DestinationHealth health, bool succeeded, DateTimeOffset now, CircuitOptions options)
    {
        var current = now - health.WindowStartedAt >= options.Window
            ? health with { WindowStartedAt = now, WindowSuccesses = 0, WindowFailures = 0 }
            : health;
        var counted = succeeded
            ? current with { WindowSuccesses = current.WindowSuccesses + 1 }
            : current with { WindowFailures = current.WindowFailures + 1 };
        return counted.WindowFailures >= options.FailureThreshold ? Open(counted, now, options) : counted;
    }

    private static DestinationHealth Open(DestinationHealth health, DateTimeOffset now, CircuitOptions options) => health with
    {
        State = CircuitState.Open,
        OpenUntil = now + options.OpenDuration,
        Generation = health.Generation + 1,
        ProbeLeaseExpiresAt = null,
        WindowStartedAt = now,
        WindowSuccesses = 0,
        WindowFailures = 0,
    };

    private static DestinationHealth Close(DestinationHealth health, DateTimeOffset now) => health with
    {
        State = CircuitState.Closed,
        OpenUntil = null,
        Generation = health.Generation + 1,
        ProbeLeaseExpiresAt = null,
        WindowStartedAt = now,
        WindowSuccesses = 0,
        WindowFailures = 0,
    };
}
