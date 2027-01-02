using System.Data;
using System.Data.Common;
using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace HookR.Storage.SqlServer;

/// <summary>
/// <see cref="IOutboxStore"/> on SQL Server, in raw SQL (card M4-02). A claim reads due rows with
/// <c>UPDLOCK, READPAST</c>, so concurrent dispatchers skip rows another holds instead of waiting, and writes the
/// lease and a new claim token from the database clock. Completion is fenced: it changes the row only while the
/// caller's claim token is still the row's and its lease has not expired. Each destination's circuit breaker (card
/// M4-04) lives in <c>destination_health</c>: the claim skips destinations whose circuit is not closed and takes at
/// most one probe per recovering destination, skips paused and deleted subscriptions (card P-07), and each recorded
/// outcome updates the circuit under a row lock.
/// </summary>
public sealed class SqlServerOutboxStore(IDbContextFactory<HookRDbContext> contextFactory, ITenantDatabaseResolver tenantResolver)
    : IOutboxStore
{
    private const string Columns =
        "id, inbox_event_id, subscription_id, state, attempt_count, next_attempt_at, lease_expires_at, claim_token, " +
        "idempotency_key, replay_id, created_at, last_error_code";

    // The state names come from the state machine's table (card M4-01), so the claim can only make moves it allows.
    private static readonly string DueCondition = $"""
        ((o.state IN ({OutboxSql.DueStates}) AND o.next_attempt_at <= @now)
          OR (o.state = '{DeliveryState.Leased}' AND o.lease_expires_at <= @now))
        """;

    // The lease is added in microseconds, the column's precision, so a sub-second lease is not truncated to zero.
    // The rows come from @due, so the update locks only the rows it claims, found by id; READPAST skips a row another
    // dispatcher took in between, and the due check runs again under the lock.
    private static readonly string ClaimUpdate = $"""
        UPDATE o
        SET state = '{DeliveryState.Leased}',
            lease_expires_at = DATEADD(microsecond, CAST(@lease_us % 1000000 AS int), DATEADD(second, CAST(@lease_us / 1000000 AS int), @now)),
            claim_token = NEWID(),
            attempt_count = o.attempt_count + 1,
            updated_at = @now
        OUTPUT {string.Join(", ", Columns.Split(", ").Select(column => "inserted." + column))}, due.generation, inserted.requeued_at, due.max_attempts, due.max_age
        FROM @due due
        INNER LOOP JOIN outbox_deliveries o WITH (READPAST, ROWLOCK) ON o.id = due.id
        WHERE o.tenant_id = @tenant AND {DueCondition};
        """;

    // Destinations with due rows, an active subscription, and no open or half-open circuit, earliest due first. Read
    // without update locks: each is then locked and checked on its own (the bulkhead, card M4-05). A health row is read
    // without READPAST, since skipping a locked one would make an open circuit look closed.
    private static readonly string CandidatesSql = $"""
        DECLARE @now datetimeoffset(6) = SYSDATETIMEOFFSET();
        SELECT TOP (@destinations) o.subscription_id
        FROM outbox_deliveries o WITH (READPAST)
        {OutboxSql.ActiveSubscription}
        OUTER APPLY (
            SELECT hh.circuit_state
            FROM destination_health hh WITH (FORCESEEK)
            WHERE hh.tenant_id = o.tenant_id AND hh.destination_key = LOWER(CONVERT(nvarchar(36), o.subscription_id))) h
        WHERE o.tenant_id = @tenant
          AND {DueCondition}
          AND (h.circuit_state IS NULL OR h.circuit_state = '{CircuitState.Closed}')
        GROUP BY o.subscription_id
        ORDER BY MIN(o.next_attempt_at), o.subscription_id;
        """;

    // Creates the destination's health row if missing (a duplicate from a concurrent insert is ignored), then locks it
    // with UPDLOCK and no READPAST, waiting for any claim, report, or probe that holds it, so claims for one destination
    // never overlap and the cap holds (the bulkhead, card M4-05). Claims take these locks in key order and no lock
    // holder waits on a claim, so they cannot deadlock. The unexpired leases are counted in a statement of their own,
    // after the lock, so under read committed snapshot the count cannot miss the leases of the claim whose commit
    // released the lock. READPAST, because this claim may hold rows that another claim waits for, and a plan that scans
    // would wait for that claim's rows. Of this destination's leases it can only leave out one that is being completed,
    // whose attempt is over.
    private const string LockDestinationSql = """
        BEGIN TRY
            INSERT INTO destination_health (tenant_id, destination_key, circuit_state, generation, window_started_at, window_successes, window_failures)
            SELECT @tenant, @key, 'Closed', 0, SYSDATETIMEOFFSET(), 0, 0
            WHERE NOT EXISTS (SELECT 1 FROM destination_health WHERE tenant_id = @tenant AND destination_key = @key);
        END TRY
        BEGIN CATCH
            IF ERROR_NUMBER() NOT IN (2601, 2627) THROW;
        END CATCH;
        SELECT circuit_state, generation, max_concurrency
        FROM destination_health WITH (UPDLOCK, ROWLOCK)
        WHERE tenant_id = @tenant AND destination_key = @key;
        SELECT COUNT(*) FROM outbox_deliveries WITH (READPAST)
        WHERE tenant_id = @tenant AND subscription_id = @subscription AND state = 'Leased' AND lease_expires_at > SYSDATETIMEOFFSET();
        """;

    // Circuits that may be waiting for a probe and have a due row of an active subscription. Read twice: without update
    // locks at the start of a claim, to keep their slots back, and with UPDLOCK, READPAST at the end, to take them.
    // READPAST makes taking a probe a conditional update that never waits: a dispatcher that cannot lock the row does
    // not see it, and one that locks it after another took the probe sees a half-open circuit with a live probe lease,
    // which DestinationCircuit.CanTakeProbe rejects.
    private static readonly string UnlockedProbeCandidatesSql = ProbeCandidates("READPAST");

    private static readonly string ProbeCandidatesSql = ProbeCandidates("UPDLOCK, READPAST, ROWLOCK");

    private static readonly string DestinationClaimSql = $"""
        DECLARE @now datetimeoffset(6) = SYSDATETIMEOFFSET();
        DECLARE @due TABLE (id uniqueidentifier PRIMARY KEY, generation bigint NOT NULL, max_attempts int NOT NULL, max_age bigint NOT NULL);
        INSERT INTO @due (id, generation, max_attempts, max_age)
        SELECT TOP (@max) o.id, @generation, s.max_attempts, s.max_age
        FROM outbox_deliveries o WITH (READPAST)
        {OutboxSql.ActiveSubscription}
        WHERE o.tenant_id = @tenant AND o.subscription_id = @subscription AND {DueCondition}
        ORDER BY o.next_attempt_at, o.id;
        {ClaimUpdate}
        """;

    private const string EnsureHealthSql = """
        IF NOT EXISTS (SELECT 1 FROM destination_health WITH (UPDLOCK, HOLDLOCK) WHERE tenant_id = @tenant AND destination_key = @key)
            INSERT INTO destination_health (tenant_id, destination_key, circuit_state, generation, window_started_at, window_successes, window_failures)
            VALUES (@tenant, @key, 'Closed', 0, SYSDATETIMEOFFSET(), 0, 0);
        """;

    private static readonly string LockHealthSql = $"""
        SELECT {OutboxSql.HealthColumns}, CAST(SYSDATETIMEOFFSET() AS datetimeoffset(6))
        FROM destination_health WITH (UPDLOCK, ROWLOCK)
        WHERE tenant_id = @tenant AND destination_key = @key;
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
        WHERE tenant_id = @tenant AND destination_key = @key;
        """;

    private static readonly string ReleasableSql = $"""
        SELECT id FROM outbox_deliveries WITH (UPDLOCK, READPAST, ROWLOCK)
        WHERE tenant_id = @tenant AND subscription_id = @subscription
          AND state IN ({OutboxSql.DueStates}) AND next_attempt_at <= SYSDATETIMEOFFSET()
        ORDER BY next_attempt_at, id;
        """;

    // SQL Server has no array parameters, so the ids and their delays travel as one JSON document. Each row is reached by
    // its id: a scan would wait for another destination's rows while this holds its own.
    private const string ReleaseSql = """
        DECLARE @now datetimeoffset(6) = SYSDATETIMEOFFSET();
        UPDATE o
        SET next_attempt_at = DATEADD(microsecond, CAST(d.us % 1000000 AS int), DATEADD(second, CAST(d.us / 1000000 AS int), @now)),
            updated_at = @now
        FROM OPENJSON(@released) WITH (id uniqueidentifier '$.id', us bigint '$.us') d
        INNER LOOP JOIN outbox_deliveries o WITH (ROWLOCK, FORCESEEK (pk_outbox_deliveries (id))) ON o.id = d.id
        WHERE o.tenant_id = @tenant;
        """;

    private static readonly string CompleteSql = $"""
        DECLARE @now datetimeoffset(6) = SYSDATETIMEOFFSET();
        UPDATE outbox_deliveries
        SET state = @state,
            next_attempt_at = CASE WHEN @retry_us IS NULL THEN next_attempt_at
                ELSE DATEADD(microsecond, CAST(@retry_us % 1000000 AS int), DATEADD(second, CAST(@retry_us / 1000000 AS int), @now)) END,
            lease_expires_at = NULL,
            claim_token = NULL,
            last_error_code = @error,
            updated_at = @now
        WHERE id = @id
          AND tenant_id = @tenant
          AND state = '{DeliveryState.Leased}'
          AND claim_token = @token
          AND lease_expires_at > @now;
        """;

    private static string ProbeCandidates(string healthHints) => $"""
        DECLARE @now datetimeoffset(6) = SYSDATETIMEOFFSET();
        SELECT h.destination_key, {string.Join(", ", OutboxSql.HealthColumns.Split(", ").Select(column => "h." + column))}, @now
        FROM destination_health h WITH ({healthHints})
        WHERE h.tenant_id = @tenant
          AND h.circuit_state <> '{CircuitState.Closed}'
          AND EXISTS (SELECT 1 FROM outbox_deliveries o WITH (READPAST) {OutboxSql.ActiveSubscription}
                      WHERE o.tenant_id = h.tenant_id AND o.subscription_id = TRY_CONVERT(uniqueidentifier, h.destination_key)
                        AND {DueCondition})
        ORDER BY h.destination_key;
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
                command.Parameters.Add(new SqlParameter("@state", SqlDbType.VarChar, 16) { Value = outcome.State.ToString() });
                command.Parameters.Add(new SqlParameter("@retry_us", SqlDbType.BigInt)
                {
                    Value = outcome.RetryAfter is { } delay ? Microseconds(delay) : DBNull.Value,
                });
                command.Parameters.Add(new SqlParameter("@error", SqlDbType.VarChar, 64) { Value = (object?)outcome.LastErrorCode ?? DBNull.Value });
                command.Parameters.Add(new SqlParameter("@id", SqlDbType.UniqueIdentifier) { Value = deliveryId });
                command.Parameters.Add(new SqlParameter("@token", SqlDbType.UniqueIdentifier) { Value = claimToken });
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
                command.Parameters.Add(new SqlParameter("@key", SqlDbType.NVarChar, 500) { Value = key });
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
        command.Parameters.Add(new SqlParameter("@destinations", SqlDbType.Int) { Value = remaining * OutboxSql.CandidateFactor });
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
        command.Parameters.Add(new SqlParameter("@key", SqlDbType.NVarChar, 500) { Value = DestinationCircuit.KeyFor(subscription) });
        command.Parameters.Add(new SqlParameter("@subscription", SqlDbType.UniqueIdentifier) { Value = subscription });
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
        command.Parameters.Add(new SqlParameter("@subscription", SqlDbType.UniqueIdentifier) { Value = subscription });
        command.Parameters.Add(new SqlParameter("@generation", SqlDbType.BigInt) { Value = generation });
        command.Parameters.Add(new SqlParameter("@max", SqlDbType.Int) { Value = max });
        command.Parameters.Add(new SqlParameter("@lease_us", SqlDbType.BigInt) { Value = Microseconds(lease) });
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
        command.Parameters.Add(new SqlParameter("@key", SqlDbType.NVarChar, 500) { Value = health.DestinationKey });
        command.Parameters.Add(new SqlParameter("@state", SqlDbType.VarChar, 16) { Value = health.State.ToString() });
        command.Parameters.Add(new SqlParameter("@open_until", SqlDbType.DateTimeOffset) { Scale = 6, Value = (object?)health.OpenUntil ?? DBNull.Value });
        command.Parameters.Add(new SqlParameter("@generation", SqlDbType.BigInt) { Value = health.Generation });
        command.Parameters.Add(new SqlParameter("@probe_lease", SqlDbType.DateTimeOffset) { Scale = 6, Value = (object?)health.ProbeLeaseExpiresAt ?? DBNull.Value });
        command.Parameters.Add(new SqlParameter("@window_started", SqlDbType.DateTimeOffset) { Scale = 6, Value = health.WindowStartedAt });
        command.Parameters.Add(new SqlParameter("@successes", SqlDbType.Int) { Value = health.WindowSuccesses });
        command.Parameters.Add(new SqlParameter("@failures", SqlDbType.Int) { Value = health.WindowFailures });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // Spreads the destination's due rows over the release jitter, so a recovered destination is not hit by all of
    // them at once (card M4-04). Rows another dispatcher holds are skipped; they are already being attempted.
    private static async Task ReleaseAsync(
        DbCommand command, string tenantId, Guid subscriptionId, CircuitOptions options, Random random, CancellationToken cancellationToken)
    {
        Prepare(command, ReleasableSql, tenantId);
        command.Parameters.Add(new SqlParameter("@subscription", SqlDbType.UniqueIdentifier) { Value = subscriptionId });
        var ids = new List<Guid>();
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                ids.Add(reader.GetGuid(0));
            }
        }

        var delays = DestinationCircuit.ReleaseDelays(ids.Count, options, random);
        var released = JsonSerializer.Serialize(ids.Select((id, i) => new { id, us = Microseconds(delays[i]) }));
        Prepare(command, ReleaseSql, tenantId);
        command.Parameters.Add(new SqlParameter("@released", SqlDbType.NVarChar, -1) { Value = released });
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
        command.Parameters.Add(new SqlParameter("@tenant", SqlDbType.NVarChar, 64) { Value = tenantId });
    }

    private static long Microseconds(TimeSpan span) => span.Ticks / TimeSpan.TicksPerMicrosecond;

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
