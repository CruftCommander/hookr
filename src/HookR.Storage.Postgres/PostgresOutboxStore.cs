using System.Data.Common;
using HookR.Core.Delivery;
using HookR.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace HookR.Storage.Postgres;

/// <summary>
/// <see cref="IOutboxStore"/> on PostgreSQL, in raw SQL (card M4-02). A claim locks due rows with
/// <c>FOR UPDATE SKIP LOCKED</c>, so concurrent dispatchers never take the same row, and writes the lease and a new
/// claim token from the database clock. Completion is fenced: it changes the row only while the caller's claim token
/// is still the row's and its lease has not expired. Each destination's circuit breaker (card M4-04) lives in
/// <c>destination_health</c>: the claim skips destinations whose circuit is not closed and takes at most one probe per
/// recovering destination, skips paused and deleted subscriptions (card P-07), and each recorded outcome updates the
/// circuit under a row lock.
/// </summary>
public sealed class PostgresOutboxStore(IDbContextFactory<HookRDbContext> contextFactory, ITenantDatabaseResolver tenantResolver)
    : IOutboxStore
{
    private const string Columns =
        "id, inbox_event_id, subscription_id, state, attempt_count, next_attempt_at, lease_expires_at, claim_token, " +
        "idempotency_key, replay_id, created_at, last_error_code";

    // The state names come from the state machine's table (card M4-01), so the claim can only make moves it allows.
    private static readonly string DueCondition = $"""
        ((o.state IN ({OutboxSql.DueStates}) AND o.next_attempt_at <= now())
          OR (o.state = '{DeliveryState.Leased}' AND o.lease_expires_at <= now()))
        """;

    private static readonly string ClaimUpdate = $"""
        UPDATE outbox_deliveries AS o
        SET state = '{DeliveryState.Leased}',
            lease_expires_at = now() + @lease,
            claim_token = gen_random_uuid(),
            attempt_count = o.attempt_count + 1,
            updated_at = now()
        FROM due
        WHERE o.id = due.id
        RETURNING {string.Join(", ", Columns.Split(", ").Select(column => "o." + column))}, due.generation, o.requeued_at, due.max_attempts, due.max_age
        """;

    // Destinations with due rows, an active subscription, and no open or half-open circuit, earliest due first. Read
    // without locks: each is then locked and checked on its own (the bulkhead, card M4-05).
    private static readonly string CandidatesSql = $"""
        SELECT o.subscription_id
        FROM outbox_deliveries o
        {OutboxSql.ActiveSubscription}
        LEFT JOIN destination_health h ON h.tenant_id = o.tenant_id AND h.destination_key = o.subscription_id::text
        WHERE o.tenant_id = @tenant
          AND {DueCondition}
          AND (h.circuit_state IS NULL OR h.circuit_state = '{CircuitState.Closed}')
        GROUP BY o.subscription_id
        ORDER BY min(o.next_attempt_at), o.subscription_id
        LIMIT @destinations
        """;

    // Creates the destination's health row if missing, then locks it, waiting for any claim, report, or probe that
    // holds it, so claims for one destination never overlap and the cap holds (the bulkhead, card M4-05). Claims take
    // these locks in key order and no lock holder waits on a claim, so they cannot deadlock. The unexpired leases are
    // counted in a statement of their own, after the lock: a statement sees the rows committed when it began, and a
    // count inside the locking statement could miss the leases of the claim whose commit released the lock.
    private const string LockDestinationSql = """
        INSERT INTO destination_health (tenant_id, destination_key, circuit_state, generation, window_started_at, window_successes, window_failures)
        VALUES (@tenant, @key, 'Closed', 0, now(), 0, 0)
        ON CONFLICT (tenant_id, destination_key) DO NOTHING;
        SELECT circuit_state, generation, max_concurrency
        FROM destination_health
        WHERE tenant_id = @tenant AND destination_key = @key
        FOR UPDATE;
        SELECT count(*)::integer FROM outbox_deliveries
        WHERE tenant_id = @tenant AND subscription_id = @subscription AND state = 'Leased' AND lease_expires_at > now();
        """;

    // Circuits that may be waiting for a probe and have a due row of an active subscription. Read twice: unlocked at
    // the start of a claim, to keep their slots back, and with FOR UPDATE SKIP LOCKED at the end, to take them. SKIP
    // LOCKED makes taking a probe a conditional update that never waits: a dispatcher that cannot lock the row does not
    // see it, and one that locks it after another took the probe sees a half-open circuit with a live probe lease,
    // which DestinationCircuit.CanTakeProbe rejects.
    private static readonly string UnlockedProbeCandidatesSql = $"""
        SELECT h.destination_key, {string.Join(", ", OutboxSql.HealthColumns.Split(", ").Select(column => "h." + column))}, now()
        FROM destination_health h
        WHERE h.tenant_id = @tenant
          AND h.circuit_state <> '{CircuitState.Closed}'
          AND EXISTS (SELECT 1 FROM outbox_deliveries o {OutboxSql.ActiveSubscription}
                      WHERE o.tenant_id = h.tenant_id AND o.subscription_id = h.destination_key::uuid AND {DueCondition})
        ORDER BY h.destination_key
        """;

    private static readonly string ProbeCandidatesSql = UnlockedProbeCandidatesSql + "\nFOR UPDATE OF h SKIP LOCKED";

    // FOR UPDATE OF o: the joined subscription is read, never locked.
    private static readonly string DestinationClaimSql = $"""
        WITH due AS (
            SELECT o.id, @generation AS generation, s.max_attempts, s.max_age
            FROM outbox_deliveries o
            {OutboxSql.ActiveSubscription}
            WHERE o.tenant_id = @tenant AND o.subscription_id = @subscription AND {DueCondition}
            ORDER BY o.next_attempt_at, o.id
            LIMIT @max
            FOR UPDATE OF o SKIP LOCKED)
        {ClaimUpdate}
        """;

    private const string EnsureHealthSql = $"""
        INSERT INTO destination_health (tenant_id, destination_key, circuit_state, generation, window_started_at, window_successes, window_failures)
        VALUES (@tenant, @key, 'Closed', 0, now(), 0, 0)
        ON CONFLICT (tenant_id, destination_key) DO NOTHING
        """;

    private static readonly string LockHealthSql = $"""
        SELECT {OutboxSql.HealthColumns}, now()
        FROM destination_health
        WHERE tenant_id = @tenant AND destination_key = @key
        FOR UPDATE
        """;

    private const string WriteHealthSql = """
        UPDATE destination_health
        SET circuit_state = @state,
            open_until = @open_until,
            generation = @generation,
            probe_lease_expires_at = @probe_lease,
            window_started_at = @window_started,
            window_successes = @successes,
            window_failures = @failures
        WHERE tenant_id = @tenant AND destination_key = @key
        """;

    private static readonly string ReleasableSql = $"""
        SELECT id FROM outbox_deliveries
        WHERE tenant_id = @tenant AND subscription_id = @subscription
          AND state IN ({OutboxSql.DueStates}) AND next_attempt_at <= now()
        ORDER BY next_attempt_at, id
        FOR UPDATE SKIP LOCKED
        """;

    private const string ReleaseSql = """
        UPDATE outbox_deliveries AS o
        SET next_attempt_at = now() + d.delay, updated_at = now()
        FROM unnest(@ids, @delays) AS d(id, delay)
        WHERE o.id = d.id AND o.tenant_id = @tenant
        """;

    private static readonly string CompleteSql = $"""
        UPDATE outbox_deliveries
        SET state = @state,
            next_attempt_at = CASE WHEN @retry_after IS NULL THEN next_attempt_at ELSE now() + @retry_after END,
            lease_expires_at = NULL,
            claim_token = NULL,
            last_error_code = @error,
            updated_at = now()
        WHERE id = @id
          AND tenant_id = @tenant
          AND state = '{DeliveryState.Leased}'
          AND claim_token = @token
          AND lease_expires_at > now()
        """;

    /// <inheritdoc />
    public async Task<IReadOnlyList<OutboxDelivery>> ClaimAsync(
        int maxCount, TimeSpan lease, int defaultMaxConcurrency, CancellationToken cancellationToken)
    {
        OutboxSql.ValidateClaim(maxCount, lease, defaultMaxConcurrency);

        return await InTenantTransactionAsync(
            async (command, tenantId) =>
            {
                // Destinations first, each under a waiting lock taken in key order; half-open probes last, under
                // skip-locked locks that never wait, so a claim never holds a probe's lock while it waits for another
                // destination. Slots for the probes that look takeable are kept back from the first step.
                var reserved = Math.Min(await CountProbeCandidatesAsync(command, tenantId, cancellationToken).ConfigureAwait(false), maxCount);
                var claimed = new List<OutboxDelivery>();
                var budget = maxCount - reserved;
                foreach (var subscription in await CandidatesAsync(command, tenantId, budget, cancellationToken).ConfigureAwait(false))
                {
                    if (claimed.Count == budget)
                    {
                        break;
                    }

                    var slot = await LockDestinationAsync(command, tenantId, subscription, cancellationToken).ConfigureAwait(false);
                    var room = OutboxSql.Room(slot, defaultMaxConcurrency, budget - claimed.Count);
                    if (room > 0)
                    {
                        claimed.AddRange(await ClaimDestinationAsync(
                            command, tenantId, subscription, slot.Generation, room, lease, cancellationToken).ConfigureAwait(false));
                    }
                }

                foreach (var probe in await TakeProbesAsync(command, tenantId, maxCount - claimed.Count, lease, cancellationToken).ConfigureAwait(false))
                {
                    claimed.AddRange(await ClaimDestinationAsync(
                        command, tenantId, Guid.Parse(probe.DestinationKey), probe.Generation, 1, lease, cancellationToken).ConfigureAwait(false));
                }

                return (IReadOnlyList<OutboxDelivery>)claimed;
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> CompleteAsync(Guid deliveryId, Guid claimToken, DeliveryOutcome outcome, CancellationToken cancellationToken)
    {
        OutboxSql.ValidateOutcome(outcome);

        return await InTenantTransactionAsync(
            async (command, tenantId) =>
            {
                Prepare(command, CompleteSql, tenantId);
                command.Parameters.Add(new NpgsqlParameter("state", outcome.State.ToString()));
                command.Parameters.Add(new NpgsqlParameter("retry_after", NpgsqlDbType.Interval) { Value = (object?)outcome.RetryAfter ?? DBNull.Value });
                command.Parameters.Add(new NpgsqlParameter("error", NpgsqlDbType.Varchar) { Value = (object?)outcome.LastErrorCode ?? DBNull.Value });
                command.Parameters.Add(new NpgsqlParameter("id", deliveryId));
                command.Parameters.Add(new NpgsqlParameter("token", claimToken));
                return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<DestinationHealth> ReportOutcomeAsync(
        CircuitReport report, CircuitOptions options, Random random, CancellationToken cancellationToken)
    {
        OutboxSql.ValidateReport(report, options, random);
        var key = DestinationCircuit.KeyFor(report.SubscriptionId);

        return await InTenantTransactionAsync(
            async (command, tenantId) =>
            {
                Prepare(command, EnsureHealthSql, tenantId);
                command.Parameters.Add(new NpgsqlParameter("key", key));
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                command.CommandText = LockHealthSql;
                DestinationHealth before;
                DateTimeOffset now;
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    before = OutboxSql.ReadHealth(reader, key, 0);
                    now = reader.GetFieldValue<DateTimeOffset>(7);
                }

                var after = DestinationCircuit.ApplyOutcome(before, report.Generation, report.Succeeded, now, options);
                if (after == before)
                {
                    return before;
                }

                await WriteHealthAsync(command, tenantId, after, cancellationToken).ConfigureAwait(false);
                if (before.State == CircuitState.HalfOpen && after.State == CircuitState.Closed)
                {
                    await ReleaseAsync(command, tenantId, report.SubscriptionId, options, random, cancellationToken).ConfigureAwait(false);
                }

                return after;
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<Guid>> CandidatesAsync(
        DbCommand command, string tenantId, int remaining, CancellationToken cancellationToken)
    {
        Prepare(command, CandidatesSql, tenantId);
        command.Parameters.Add(new NpgsqlParameter("destinations", remaining * OutboxSql.CandidateFactor));
        var subscriptions = new List<Guid>();
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                subscriptions.Add(reader.GetGuid(0));
            }
        }

        // Health rows are created in key order, so two claims inserting the same new keys cannot wait on each other.
        return [.. subscriptions.OrderBy(DestinationCircuit.KeyFor, StringComparer.Ordinal)];
    }

    private static async Task<DestinationSlot> LockDestinationAsync(
        DbCommand command, string tenantId, Guid subscription, CancellationToken cancellationToken)
    {
        Prepare(command, LockDestinationSql, tenantId);
        command.Parameters.Add(new NpgsqlParameter("key", DestinationCircuit.KeyFor(subscription)));
        command.Parameters.Add(new NpgsqlParameter("subscription", subscription));
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            // The row exists: the batch inserted it if it was missing.
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            var (state, generation, maxConcurrency) = OutboxSql.ReadLockedHealth(reader);
            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            return new DestinationSlot(state, generation, maxConcurrency, reader.GetInt32(0));
        }
    }

    private static async Task<IReadOnlyList<OutboxDelivery>> ClaimDestinationAsync(
        DbCommand command, string tenantId, Guid subscription, long generation, int max, TimeSpan lease, CancellationToken cancellationToken)
    {
        Prepare(command, DestinationClaimSql, tenantId);
        command.Parameters.Add(new NpgsqlParameter("subscription", subscription));
        command.Parameters.Add(new NpgsqlParameter("generation", NpgsqlDbType.Bigint) { Value = generation });
        command.Parameters.Add(new NpgsqlParameter("max", max));
        command.Parameters.Add(new NpgsqlParameter("lease", NpgsqlDbType.Interval) { Value = lease });
        return await ReadClaimsAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> CountProbeCandidatesAsync(DbCommand command, string tenantId, CancellationToken cancellationToken) =>
        (await ReadProbeCandidatesAsync(command, tenantId, UnlockedProbeCandidatesSql, cancellationToken).ConfigureAwait(false)).Count;

    private static async Task<IReadOnlyList<DestinationHealth>> TakeProbesAsync(
        DbCommand command, string tenantId, int maxCount, TimeSpan lease, CancellationToken cancellationToken)
    {
        var taken = (await ReadProbeCandidatesAsync(command, tenantId, ProbeCandidatesSql, cancellationToken).ConfigureAwait(false))
            .Take(maxCount)
            .Select(candidate => DestinationCircuit.TakeProbe(candidate.Health, candidate.Now, lease))
            .ToList();
        foreach (var probe in taken)
        {
            await WriteHealthAsync(command, tenantId, probe, cancellationToken).ConfigureAwait(false);
        }

        return taken;
    }

    // The circuits DestinationCircuit.CanTakeProbe admits, read with the given statement.
    private static async Task<IReadOnlyList<(DestinationHealth Health, DateTimeOffset Now)>> ReadProbeCandidatesAsync(
        DbCommand command, string tenantId, string sql, CancellationToken cancellationToken)
    {
        Prepare(command, sql, tenantId);
        var candidates = new List<(DestinationHealth Health, DateTimeOffset Now)>();
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                candidates.Add((OutboxSql.ReadHealth(reader, reader.GetString(0), 1), reader.GetFieldValue<DateTimeOffset>(8)));
            }
        }

        return [.. candidates.Where(candidate => DestinationCircuit.CanTakeProbe(candidate.Health, candidate.Now))];
    }

    private static async Task WriteHealthAsync(DbCommand command, string tenantId, DestinationHealth health, CancellationToken cancellationToken)
    {
        Prepare(command, WriteHealthSql, tenantId);
        command.Parameters.Add(new NpgsqlParameter("key", health.DestinationKey));
        command.Parameters.Add(new NpgsqlParameter("state", health.State.ToString()));
        command.Parameters.Add(new NpgsqlParameter("open_until", NpgsqlDbType.TimestampTz) { Value = (object?)health.OpenUntil ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("generation", health.Generation));
        command.Parameters.Add(new NpgsqlParameter("probe_lease", NpgsqlDbType.TimestampTz) { Value = (object?)health.ProbeLeaseExpiresAt ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("window_started", health.WindowStartedAt));
        command.Parameters.Add(new NpgsqlParameter("successes", health.WindowSuccesses));
        command.Parameters.Add(new NpgsqlParameter("failures", health.WindowFailures));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // Spreads the destination's due rows over the release jitter, so a recovered destination is not hit by all of
    // them at once (card M4-04). Rows another dispatcher holds are skipped; they are already being attempted.
    private static async Task ReleaseAsync(
        DbCommand command, string tenantId, Guid subscriptionId, CircuitOptions options, Random random, CancellationToken cancellationToken)
    {
        Prepare(command, ReleasableSql, tenantId);
        command.Parameters.Add(new NpgsqlParameter("subscription", subscriptionId));
        var ids = new List<Guid>();
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                ids.Add(reader.GetGuid(0));
            }
        }

        Prepare(command, ReleaseSql, tenantId);
        command.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = ids.ToArray() });
        command.Parameters.Add(new NpgsqlParameter("delays", NpgsqlDbType.Array | NpgsqlDbType.Interval)
        {
            Value = DestinationCircuit.ReleaseDelays(ids.Count, options, random).ToArray(),
        });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<OutboxDelivery>> ReadClaimsAsync(DbCommand command, CancellationToken cancellationToken)
    {
        var claimed = new List<OutboxDelivery>();
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                claimed.Add(OutboxSql.ReadClaimedWithGeneration(reader));
            }
        }

        return claimed;
    }

    private static void Prepare(DbCommand command, string sql, string tenantId)
    {
        command.CommandText = sql;
        command.Parameters.Clear();
        command.Parameters.Add(new NpgsqlParameter("tenant", tenantId));
    }

    private async Task<T> InTenantTransactionAsync<T>(Func<DbCommand, string, Task<T>> work, CancellationToken cancellationToken)
    {
        var tenant = await tenantResolver.ResolveAsync(cancellationToken).ConfigureAwait(false);
        var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (context.ConfigureAwait(false))
        {
            var transaction = await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                await TenantScope.SetAsync(context, tenant.TenantId, cancellationToken).ConfigureAwait(false);

                var command = context.Database.GetDbConnection().CreateCommand();
                await using (command.ConfigureAwait(false))
                {
                    command.Transaction = transaction.GetDbTransaction();
                    var result = await work(command, tenant.TenantId).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return result;
                }
            }
        }
    }
}
