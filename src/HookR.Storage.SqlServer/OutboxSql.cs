using System.Data.Common;
using HookR.Core.Delivery;
using HookR.Core.Storage;

namespace HookR.Storage.SqlServer;

/// <summary>What the outbox store's claim and completion share: argument checks, the due states, and row reading.</summary>
internal static class OutboxSql
{
    /// <summary>
    /// The states a due row is claimed from, as a SQL list. Taken from the state machine's sources of
    /// <see cref="DeliveryState.Leased"/>, minus <see cref="DeliveryState.Leased"/> itself, which is claimed only once
    /// its lease has expired.
    /// </summary>
    public static readonly string DueStates = string.Join(
        ", ",
        DeliveryStateMachine.SourcesOf(DeliveryState.Leased)
            .Where(state => state != DeliveryState.Leased)
            .Select(state => $"'{state}'"));

    /// <summary>The <c>destination_health</c> columns <see cref="ReadHealth"/> reads, in order.</summary>
    public const string HealthColumns =
        "circuit_state, open_until, generation, probe_lease_expires_at, window_started_at, window_successes, window_failures";

    /// <summary>
    /// How many candidate destinations a claim reads per row it still wants. More than one, because another dispatcher
    /// may be claiming the first few, and a skipped destination should not leave the claim short.
    /// </summary>
    public const int CandidateFactor = 4;

    /// <summary>
    /// Joins outbox row <c>o</c> to its subscription <c>s</c>, leaving out rows whose subscription is paused or deleted
    /// (card P-07). The claim reads the subscription and takes no update lock on it, so the lock order of card M4-05
    /// stands: destinations in key order, then outbox rows. It may wait a moment for a change to that subscription to
    /// commit. That cannot deadlock: an update holds nothing else, and a delete takes the destination first, as a claim
    /// does. The seek on the primary key reads the row in one place, so it cannot deadlock with a change that also
    /// moves the row in <c>ix_subscriptions_source</c>.
    /// </summary>
    public const string ActiveSubscription =
        "JOIN subscriptions s WITH (FORCESEEK (pk_subscriptions (id))) " +
        "ON s.id = o.subscription_id AND s.tenant_id = o.tenant_id AND s.paused = 0 AND s.deleted_at IS NULL";

    /// <summary>
    /// Keeps the outbox rows <c>o</c> of one destination: those of every subscription with its key (card P-16), paused and
    /// deleted ones included. The subscriptions are read through their primary key, for the same reason as in
    /// <see cref="ActiveSubscription"/>.
    /// </summary>
    public const string OfDestination =
        "o.subscription_id IN (SELECT k.id FROM subscriptions k WITH (INDEX (pk_subscriptions)) WHERE k.tenant_id = @tenant AND k.destination_key = @key)";

    private static readonly DeliveryState[] Outcomes = [DeliveryState.Delivered, DeliveryState.Retrying, DeliveryState.DeadLettered];

    public static void ValidateClaim(int maxCount, TimeSpan lease, int defaultMaxConcurrency)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(defaultMaxConcurrency);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);
    }

    /// <summary>
    /// Rejects an outcome that is not an attempt's result (the state machine also lets a leased row be reclaimed,
    /// cancelled, or erased, but those are not outcomes), and a retry
    /// without a delay (or a delay on anything but a retry), before any SQL runs.
    /// </summary>
    public static void ValidateOutcome(DeliveryOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (!Outcomes.Contains(outcome.State))
        {
            throw new InvalidDeliveryTransitionException(DeliveryState.Leased, outcome.State);
        }

        if ((outcome.State == DeliveryState.Retrying) != outcome.RetryAfter.HasValue)
        {
            throw new ArgumentException("A retry needs a RetryAfter delay, and only a retry may carry one.", nameof(outcome));
        }

        if (outcome.RetryAfter < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(outcome), "RetryAfter cannot be negative.");
        }
    }

    /// <summary>
    /// Reads one claimed row, selected in the column order the stores use. A claimed row always has a lease and a claim
    /// token; the replay id and error code may be null (<c>as</c> maps <see cref="DBNull"/> to null).
    /// </summary>
    public static OutboxDelivery ReadClaimed(DbDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetGuid(2),
        Enum.Parse<DeliveryState>(reader.GetString(3)),
        reader.GetInt32(4),
        reader.GetFieldValue<DateTimeOffset>(5),
        reader.GetFieldValue<DateTimeOffset>(6),
        reader.GetGuid(7),
        reader.GetString(8),
        reader.GetValue(9) as Guid?,
        reader.GetFieldValue<DateTimeOffset>(10),
        reader.GetValue(11) as string);

    /// <summary>
    /// Reads a claimed row followed by its circuit generation (column 12), its requeue time (column 13), its
    /// subscription's maximum attempts and age (columns 14 and 15), and its destination's key (column 16), the shape every
    /// claim statement returns.
    /// </summary>
    public static OutboxDelivery ReadClaimedWithGeneration(DbDataReader reader) => ReadClaimed(reader) with
    {
        CircuitGeneration = reader.GetInt64(12),
        RequeuedAt = NullableTime(reader, 13),
        MaxAttempts = reader.GetInt32(14),
        MaxAge = TimeSpan.FromSeconds(reader.GetInt64(15)),
        DestinationKey = reader.GetString(16),
    };

    /// <summary>Checks a circuit report's arguments before any SQL runs.</summary>
    public static void ValidateReport(CircuitReport report, CircuitOptions options, Random random)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(random);
    }

    /// <summary>Reads <see cref="HealthColumns"/> starting at <paramref name="first"/>.</summary>
    public static DestinationHealth ReadHealth(DbDataReader reader, string destinationKey, int first) => new(
        destinationKey,
        Enum.Parse<CircuitState>(reader.GetString(first)),
        NullableTime(reader, first + 1),
        reader.GetInt64(first + 2),
        NullableTime(reader, first + 3),
        reader.GetFieldValue<DateTimeOffset>(first + 4),
        reader.GetInt32(first + 5),
        reader.GetInt32(first + 6));

    private static DateTimeOffset? NullableTime(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateTimeOffset>(ordinal);

    /// <summary>Reads a locked destination's circuit state, generation, and cap (null for the default).</summary>
    public static (CircuitState State, long Generation, int? MaxConcurrency) ReadLockedHealth(DbDataReader reader) => (
        Enum.Parse<CircuitState>(reader.GetString(0)),
        reader.GetInt64(1),
        reader.GetValue(2) as int?);

    /// <summary>
    /// How many rows a claim may take for one locked destination: none unless its circuit is closed; otherwise its cap
    /// minus its unexpired leases, and never more than the claim still wants.
    /// </summary>
    public static int Room(DestinationSlot slot, int defaultMaxConcurrency, int wanted) => slot.State == CircuitState.Closed
        ? Math.Min((slot.MaxConcurrency ?? defaultMaxConcurrency) - slot.Leased, wanted)
        : 0;
}

/// <summary>A destination's health row as the claim sees it under its lock.</summary>
internal sealed record DestinationSlot(CircuitState State, long Generation, int? MaxConcurrency, int Leased);
