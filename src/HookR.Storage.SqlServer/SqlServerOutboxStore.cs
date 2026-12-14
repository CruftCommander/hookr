using System.Data;
using System.Data.Common;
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
/// caller's claim token is still the row's and its lease has not expired.
/// </summary>
public sealed class SqlServerOutboxStore(IDbContextFactory<HookRDbContext> contextFactory, ITenantDatabaseResolver tenantResolver)
    : IOutboxStore
{
    private const string Columns =
        "id, inbox_event_id, subscription_id, state, attempt_count, next_attempt_at, lease_expires_at, claim_token, " +
        "idempotency_key, replay_id, created_at, last_error_code";

    // The lease is added in microseconds, the column's precision, so a sub-second lease is not truncated to zero.
    private static readonly string ClaimSql = $"""
        DECLARE @now datetimeoffset(6) = SYSDATETIMEOFFSET();
        WITH due AS (
            SELECT TOP (@max) *
            FROM outbox_deliveries WITH (UPDLOCK, READPAST, ROWLOCK)
            WHERE tenant_id = @tenant
              AND ((state IN ({OutboxSql.DueStates}) AND next_attempt_at <= @now)
                OR (state = '{DeliveryState.Leased}' AND lease_expires_at <= @now))
            ORDER BY next_attempt_at, id)
        UPDATE due
        SET state = '{DeliveryState.Leased}',
            lease_expires_at = DATEADD(microsecond, CAST(@lease_us % 1000000 AS int), DATEADD(second, CAST(@lease_us / 1000000 AS int), @now)),
            claim_token = NEWID(),
            attempt_count = attempt_count + 1,
            updated_at = @now
        OUTPUT {string.Join(", ", Columns.Split(", ").Select(column => "inserted." + column))};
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

    /// <inheritdoc />
    public async Task<IReadOnlyList<OutboxDelivery>> ClaimAsync(int maxCount, TimeSpan lease, CancellationToken cancellationToken)
    {
        OutboxSql.ValidateClaim(maxCount, lease);

        return await InTenantTransactionAsync(
            async (command, tenantId) =>
            {
                command.CommandText = ClaimSql;
                command.Parameters.Add(new SqlParameter("@tenant", SqlDbType.NVarChar, 64) { Value = tenantId });
                command.Parameters.Add(new SqlParameter("@max", SqlDbType.Int) { Value = maxCount });
                command.Parameters.Add(new SqlParameter("@lease_us", SqlDbType.BigInt) { Value = Microseconds(lease) });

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
                command.Parameters.Add(new SqlParameter("@state", SqlDbType.VarChar, 16) { Value = outcome.State.ToString() });
                command.Parameters.Add(new SqlParameter("@retry_us", SqlDbType.BigInt)
                {
                    Value = outcome.RetryAfter is { } delay ? Microseconds(delay) : DBNull.Value,
                });
                command.Parameters.Add(new SqlParameter("@error", SqlDbType.VarChar, 64) { Value = (object?)outcome.LastErrorCode ?? DBNull.Value });
                command.Parameters.Add(new SqlParameter("@id", SqlDbType.UniqueIdentifier) { Value = deliveryId });
                command.Parameters.Add(new SqlParameter("@tenant", SqlDbType.NVarChar, 64) { Value = tenantId });
                command.Parameters.Add(new SqlParameter("@token", SqlDbType.UniqueIdentifier) { Value = claimToken });
                return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
            },
            cancellationToken).ConfigureAwait(false);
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
