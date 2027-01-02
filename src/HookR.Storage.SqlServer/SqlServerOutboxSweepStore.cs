using System.Data;
using HookR.Core.Delivery;
using HookR.Core.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace HookR.Storage.SqlServer;

/// <summary>
/// <see cref="IOutboxSweepStore"/> on SQL Server, in raw SQL (card P-08). A sweep locks outbox rows only, skipping the ones
/// another transaction holds, and waits for no destination or dispatcher. So it stays outside the lock order of card
/// M4-05 and cannot be part of a deadlock.
/// </summary>
public sealed class SqlServerOutboxSweepStore(IDbContextFactory<HookRDbContext> contextFactory, ITenantDatabaseResolver tenantResolver)
    : IOutboxSweepStore
{
    // DueStates is every state a claim starts from except Leased. The state machine lets each of them move to both
    // DeadLettered and Cancelled.
    //
    // As in a claim, the rows are found without update locks, then locked and checked again by id, READPAST skipping any
    // that another transaction took in between. The subscription is read by a seek on its primary key, which cannot
    // deadlock with a change that also moves the row in ix_subscriptions_source.
    private static readonly string SweepSql = $"""
        DECLARE @now datetimeoffset(6) = SYSDATETIMEOFFSET();
        DECLARE @ended TABLE (id uniqueidentifier PRIMARY KEY, age_from datetimeoffset(6) NOT NULL, deleted bit NOT NULL);
        INSERT INTO @ended (id, age_from, deleted)
        SELECT TOP (@max) o.id, COALESCE(o.requeued_at, o.created_at), CASE WHEN s.deleted_at IS NULL THEN 0 ELSE 1 END
        FROM outbox_deliveries o WITH (READPAST)
        JOIN subscriptions s WITH (FORCESEEK (pk_subscriptions (id))) ON s.id = o.subscription_id AND s.tenant_id = o.tenant_id
        WHERE o.tenant_id = @tenant
          AND o.state IN ({OutboxSql.DueStates})
          AND (s.deleted_at IS NOT NULL
               OR DATEDIFF_BIG(microsecond, COALESCE(o.requeued_at, o.created_at), @now) > s.max_age * 1000000)
        ORDER BY o.next_attempt_at, o.id;
        UPDATE o
        SET state = CASE WHEN ended.deleted = 1 THEN '{DeliveryState.Cancelled}' ELSE '{DeliveryState.DeadLettered}' END,
            last_error_code = CASE WHEN ended.deleted = 1 THEN o.last_error_code ELSE '{Dispatcher.MaxAgeErrorCode}' END,
            updated_at = @now
        OUTPUT inserted.state
        FROM @ended ended
        INNER LOOP JOIN outbox_deliveries o WITH (READPAST, ROWLOCK) ON o.id = ended.id
        WHERE o.tenant_id = @tenant
          AND o.state IN ({OutboxSql.DueStates})
          AND COALESCE(o.requeued_at, o.created_at) = ended.age_from;
        """;

    /// <inheritdoc />
    public async Task<SweepResult> SweepAsync(int maxCount, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);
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
                    command.CommandText = SweepSql;
                    command.Parameters.Add(new SqlParameter("@tenant", SqlDbType.NVarChar, 64) { Value = tenant.TenantId });
                    command.Parameters.Add(new SqlParameter("@max", SqlDbType.Int) { Value = maxCount });
                    var states = new List<string>();
                    var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    await using (reader.ConfigureAwait(false))
                    {
                        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            states.Add(reader.GetString(0));
                        }
                    }

                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    var cancelled = states.Count(state => state == nameof(DeliveryState.Cancelled));
                    return new SweepResult(states.Count - cancelled, cancelled);
                }
            }
        }
    }
}
