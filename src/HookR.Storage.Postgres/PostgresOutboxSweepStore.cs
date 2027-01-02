using HookR.Core.Delivery;
using HookR.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace HookR.Storage.Postgres;

/// <summary>
/// <see cref="IOutboxSweepStore"/> on PostgreSQL, in raw SQL (card P-08). A sweep locks outbox rows only, skipping the ones
/// another transaction holds, and waits for no destination or dispatcher. So it stays outside the lock order of card
/// M4-05 and cannot be part of a deadlock.
/// </summary>
public sealed class PostgresOutboxSweepStore(IDbContextFactory<HookRDbContext> contextFactory, ITenantDatabaseResolver tenantResolver)
    : IOutboxSweepStore
{
    // DueStates is every state a claim starts from except Leased. The state machine lets each of them move to both
    // DeadLettered and Cancelled.
    private static readonly string SweepSql = $"""
        WITH ended AS (
            SELECT o.id, s.deleted_at IS NOT NULL AS deleted
            FROM outbox_deliveries o
            JOIN subscriptions s ON s.id = o.subscription_id AND s.tenant_id = o.tenant_id
            WHERE o.tenant_id = @tenant
              AND o.state IN ({OutboxSql.DueStates})
              AND (s.deleted_at IS NOT NULL OR now() - coalesce(o.requeued_at, o.created_at) > s.max_age)
            ORDER BY o.next_attempt_at, o.id
            LIMIT @max
            FOR UPDATE OF o SKIP LOCKED)
        UPDATE outbox_deliveries AS o
        SET state = CASE WHEN ended.deleted THEN '{DeliveryState.Cancelled}' ELSE '{DeliveryState.DeadLettered}' END,
            last_error_code = CASE WHEN ended.deleted THEN o.last_error_code ELSE '{Dispatcher.MaxAgeErrorCode}' END,
            updated_at = now()
        FROM ended
        WHERE o.id = ended.id
        RETURNING o.state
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
                    command.Parameters.Add(new NpgsqlParameter("tenant", tenant.TenantId));
                    command.Parameters.Add(new NpgsqlParameter("max", maxCount));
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
