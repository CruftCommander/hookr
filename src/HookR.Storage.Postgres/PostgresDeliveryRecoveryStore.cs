using System.Data.Common;
using HookR.Core.Delivery;
using HookR.Core.Storage;
using HookR.Storage.Postgres.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace HookR.Storage.Postgres;

/// <summary>
/// <see cref="IDeliveryRecoveryStore"/> on PostgreSQL (card M4-06). Replay writes new outbox rows through EF Core;
/// count and requeue are raw SQL over one shared filter, so the dry run counts exactly the rows the requeue moves, and
/// the requeue's next attempt time comes from the database clock.
/// </summary>
public sealed class PostgresDeliveryRecoveryStore(IDbContextFactory<HookRDbContext> contextFactory, ITenantDatabaseResolver tenantResolver)
    : IDeliveryRecoveryStore
{
    // Each condition is skipped when its parameter is null, so an empty filter matches every dead letter.
    private const string DeadLetterMatch = """
        FROM outbox_deliveries o
        JOIN inbox_events e ON e.tenant_id = o.tenant_id AND e.id = o.inbox_event_id
        WHERE o.tenant_id = @tenant
          AND o.state = 'DeadLettered'
          AND (@subscription IS NULL OR o.subscription_id = @subscription)
          AND (@source IS NULL OR e.source = @source)
          AND (@type IS NULL OR e.ce_type = @type)
          AND (@from IS NULL OR e.received_at >= @from)
          AND (@to IS NULL OR e.received_at < @to)
        """;

    private const string CountSql = "SELECT count(*)::integer\n" + DeadLetterMatch;

    // The state machine allows DeadLettered -> Pending (requeue) and nothing else from here, and the WHERE re-checks the
    // state, so a row that left DeadLettered since the dry run is not touched. SKIP LOCKED leaves out a row that a delete
    // or another requeue is changing: waiting for it while holding others could deadlock.
    private const string RequeueSql = "WITH dead AS (SELECT o.id\n" + DeadLetterMatch + "\nFOR UPDATE OF o SKIP LOCKED)\n" + """
        UPDATE outbox_deliveries AS r
        SET state = 'Pending', attempt_count = 0, next_attempt_at = now(), requeued_at = now(), updated_at = now()
        FROM dead
        WHERE r.id = dead.id
        """;

    /// <inheritdoc />
    public async Task<ReplayResult> ReplayAsync(Guid eventId, Guid replayId, CancellationToken cancellationToken)
    {
        var tenant = await tenantResolver.ResolveAsync(cancellationToken).ConfigureAwait(false);
        var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (context.ConfigureAwait(false))
        {
            var transaction = await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                await TenantScope.SetAsync(context, tenant.TenantId, cancellationToken).ConfigureAwait(false);

                if (!await context.InboxEvents.AnyAsync(e => e.TenantId == tenant.TenantId && e.Id == eventId, cancellationToken).ConfigureAwait(false))
                {
                    return new ReplayResult(ReplayStatus.NotFound, 0);
                }

                var rows = await context.OutboxDeliveries
                    .Where(d => d.TenantId == tenant.TenantId && d.InboxEventId == eventId)
                    .Select(d => new
                    {
                        d.SubscriptionId,
                        d.State,
                        Deleted = context.Subscriptions.Any(s => s.TenantId == tenant.TenantId && s.Id == d.SubscriptionId && s.DeletedAt != null),
                    })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                // An event delivered before its subscription was deleted has no cancelled row to say so (card P-07).
                var deleted = rows.Where(row => row.Deleted).Select(row => row.SubscriptionId).ToHashSet();
                var subscriptions = ReplayTargets.Select(rows.Select(row => (row.SubscriptionId, row.State)))
                    .Where(subscriptionId => !deleted.Contains(subscriptionId))
                    .ToList();
                foreach (var subscriptionId in subscriptions)
                {
                    context.OutboxDeliveries.Add(new OutboxDeliveryRow
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = tenant.TenantId,
                        InboxEventId = eventId,
                        SubscriptionId = subscriptionId,
                        State = DeliveryState.Pending,
                        IdempotencyKey = eventId.ToString(),
                        ReplayId = replayId,
                    });
                }

                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return subscriptions.Count == 0
                    ? new ReplayResult(ReplayStatus.NothingToReplay, 0)
                    : new ReplayResult(ReplayStatus.Replayed, subscriptions.Count);
            }
        }
    }

    /// <inheritdoc />
    public Task<int> CountDeadLettersAsync(DeadLetterFilter filter, CancellationToken cancellationToken) =>
        RunFilteredAsync(CountSql, filter, scalar: true, cancellationToken);

    /// <inheritdoc />
    public Task<int> RequeueAsync(DeadLetterFilter filter, CancellationToken cancellationToken) =>
        RunFilteredAsync(RequeueSql, filter, scalar: false, cancellationToken);

    private async Task<int> RunFilteredAsync(string sql, DeadLetterFilter filter, bool scalar, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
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
                    command.CommandText = sql;
                    AddFilter(command, tenant.TenantId, filter);
                    var result = scalar
                        ? (int)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!
                        : await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return result;
                }
            }
        }
    }

    private static void AddFilter(DbCommand command, string tenantId, DeadLetterFilter filter)
    {
        command.Parameters.Add(new NpgsqlParameter("tenant", tenantId));
        command.Parameters.Add(new NpgsqlParameter("subscription", NpgsqlDbType.Uuid) { Value = (object?)filter.SubscriptionId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("source", NpgsqlDbType.Varchar) { Value = (object?)filter.Source ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("type", NpgsqlDbType.Varchar) { Value = (object?)filter.Type ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("from", NpgsqlDbType.TimestampTz) { Value = (object?)filter.ReceivedFrom?.ToUniversalTime() ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("to", NpgsqlDbType.TimestampTz) { Value = (object?)filter.ReceivedTo?.ToUniversalTime() ?? DBNull.Value });
    }
}
