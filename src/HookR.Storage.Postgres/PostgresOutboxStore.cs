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
/// is still the row's and its lease has not expired.
/// </summary>
public sealed class PostgresOutboxStore(IDbContextFactory<HookRDbContext> contextFactory, ITenantDatabaseResolver tenantResolver)
    : IOutboxStore
{
    private const string Columns =
        "id, inbox_event_id, subscription_id, state, attempt_count, next_attempt_at, lease_expires_at, claim_token, " +
        "idempotency_key, replay_id, created_at, last_error_code";

    // The state names come from the state machine's table (card M4-01), so the claim can only make moves it allows.
    private static readonly string ClaimSql = $"""
        WITH due AS (
            SELECT id FROM outbox_deliveries
            WHERE tenant_id = @tenant
              AND ((state IN ({OutboxSql.DueStates}) AND next_attempt_at <= now())
                OR (state = '{DeliveryState.Leased}' AND lease_expires_at <= now()))
            ORDER BY next_attempt_at, id
            LIMIT @max
            FOR UPDATE SKIP LOCKED)
        UPDATE outbox_deliveries AS o
        SET state = '{DeliveryState.Leased}',
            lease_expires_at = now() + @lease,
            claim_token = gen_random_uuid(),
            attempt_count = o.attempt_count + 1,
            updated_at = now()
        FROM due
        WHERE o.id = due.id
        RETURNING {string.Join(", ", Columns.Split(", ").Select(column => "o." + column))}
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
    public async Task<IReadOnlyList<OutboxDelivery>> ClaimAsync(int maxCount, TimeSpan lease, CancellationToken cancellationToken)
    {
        OutboxSql.ValidateClaim(maxCount, lease);

        return await InTenantTransactionAsync(
            async (command, tenantId) =>
            {
                command.CommandText = ClaimSql;
                command.Parameters.Add(new NpgsqlParameter("tenant", tenantId));
                command.Parameters.Add(new NpgsqlParameter("max", maxCount));
                command.Parameters.Add(new NpgsqlParameter("lease", NpgsqlDbType.Interval) { Value = lease });

                var claimed = new List<OutboxDelivery>();
                var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        claimed.Add(OutboxSql.ReadClaimed(reader));
                    }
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
                command.CommandText = CompleteSql;
                command.Parameters.Add(new NpgsqlParameter("state", outcome.State.ToString()));
                command.Parameters.Add(new NpgsqlParameter("retry_after", NpgsqlDbType.Interval) { Value = (object?)outcome.RetryAfter ?? DBNull.Value });
                command.Parameters.Add(new NpgsqlParameter("error", NpgsqlDbType.Varchar) { Value = (object?)outcome.LastErrorCode ?? DBNull.Value });
                command.Parameters.Add(new NpgsqlParameter("id", deliveryId));
                command.Parameters.Add(new NpgsqlParameter("tenant", tenantId));
                command.Parameters.Add(new NpgsqlParameter("token", claimToken));
                return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
            },
            cancellationToken).ConfigureAwait(false);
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
