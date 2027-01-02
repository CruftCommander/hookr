using HookR.Core.Delivery;
using HookR.Core.Routing;
using HookR.Core.Storage;
using HookR.Storage.SqlServer.Entities;
using Microsoft.EntityFrameworkCore;

namespace HookR.Storage.SqlServer;

/// <summary>
/// <see cref="ISubscriptionStore"/> on SQL Server (card P-05). Every call is one transaction that sets the tenant first.
/// Reads and writes go through EF Core; the locks and the deletion are raw SQL, so their times and claim tokens come from
/// the database.
/// </summary>
public sealed class SqlServerSubscriptionStore(IDbContextFactory<HookRDbContext> contextFactory, ITenantDatabaseResolver tenantResolver)
    : ISubscriptionStore
{
    // The states come from the state machine, so a new cancellable state is included here.
    private static readonly string CancellableStates =
        string.Join(", ", DeliveryStateMachine.SourcesOf(DeliveryState.Cancelled).Select(state => $"'{state}'"));

    // {0} tenant, {1} subscription. The update must lock this subscription's rows and no others. A plain update by
    // subscription can scan the tenant's rows, and so wait for one that a claim holds while that claim waits for this
    // destination: a deadlock (seen in the checks of pull request 41). Nor may it find its rows through the index on the
    // state and then lock them, because a completion and the sweep lock the row first and its index entries second. So:
    // 1. Read created_at from that index alone, which holds it as part of the clustered key.
    // 2. Look up the ids without locks, since rows of other destinations share a created_at. Neither ids nor owners change.
    // 3. Update by id, and check the state again under the lock.
    // A row that moves in the index during step 1 can be missed, hence the loop. It ends, because the caller holds the
    // destination, so no claim can lease a row again meanwhile.
    private static readonly string CancelDeliveriesSql = $$"""
        DECLARE @times TABLE (created_at datetimeoffset(6) PRIMARY KEY);
        DECLARE @ids TABLE (id uniqueidentifier PRIMARY KEY);
        WHILE 1 = 1
        BEGIN
            DELETE FROM @times;
            DELETE FROM @ids;
            INSERT INTO @times (created_at)
            SELECT DISTINCT created_at
            FROM outbox_deliveries WITH (FORCESEEK (ix_outbox_deliveries_subscription_state (tenant_id, subscription_id)))
            WHERE tenant_id = {0} AND subscription_id = {1} AND state IN ({{CancellableStates}});
            IF @@ROWCOUNT = 0 BREAK;
            INSERT INTO @ids (id)
            SELECT DISTINCT o.id
            FROM @times t
            INNER LOOP JOIN outbox_deliveries o WITH (NOLOCK, FORCESEEK (ix_outbox_deliveries_created (tenant_id, created_at)))
              ON o.tenant_id = {0} AND o.created_at = t.created_at
            WHERE o.subscription_id = {1};
            UPDATE o
            SET state = '{{DeliveryState.Cancelled}}', claim_token = NEWID(), lease_expires_at = NULL, updated_at = CAST(SYSUTCDATETIME() AS datetimeoffset(6))
            FROM @ids i
            INNER LOOP JOIN outbox_deliveries o WITH (ROWLOCK, FORCESEEK (pk_outbox_deliveries (id))) ON o.id = i.id
            WHERE o.tenant_id = {0} AND o.subscription_id = {1} AND o.state IN ({{CancellableStates}});
        END;
        """;

    /// <inheritdoc />
    public async Task<IReadOnlyList<Subscription>> ListAsync(string source, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        return await InTenantTransactionAsync(
            (context, tenantId) => ListAsync(Live(context, tenantId).Where(s => s.Source == source), cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Subscription>> ListAllAsync(CancellationToken cancellationToken) =>
        await InTenantTransactionAsync(
            (context, tenantId) => ListAsync(Live(context, tenantId), cancellationToken),
            cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<Subscription?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await InTenantTransactionAsync(
            (context, tenantId) => Live(context, tenantId).SingleOrDefaultAsync(s => s.Id == id, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        return row?.ToSubscription();
    }

    /// <inheritdoc />
    public async Task CreateAsync(Subscription subscription, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ThrowIfNotStorable(subscription);
        await InTenantTransactionAsync(
            (context, tenantId) =>
            {
                context.Subscriptions.Add(SubscriptionRow.From(subscription, tenantId));
                return context.SaveChangesAsync(cancellationToken);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> UpdateAsync(Subscription subscription, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ThrowIfNotStorable(subscription);

        // One statement over the named columns, so an update never touches created_at or a deletion.
        var updated = await InTenantTransactionAsync(
            (context, tenantId) =>
            {
                var row = SubscriptionRow.From(subscription, tenantId);
                return Live(context, tenantId).Where(s => s.Id == row.Id).ExecuteUpdateAsync(
                    set => set
                        .SetProperty(s => s.Source, row.Source)
                        .SetProperty(s => s.EventTypePatterns, row.EventTypePatterns)
                        .SetProperty(s => s.AttributeFilter, row.AttributeFilter)
                        .SetProperty(s => s.Destination, row.Destination)
                        .SetProperty(s => s.DestinationKey, row.DestinationKey)
                        .SetProperty(s => s.MaxAttempts, row.MaxAttempts)
                        .SetProperty(s => s.MaxAge, row.MaxAge)
                        .SetProperty(s => s.Paused, row.Paused)
                        .SetProperty(s => s.SigningSecretRefs, row.SigningSecretRefs)
                        .SetProperty(s => s.UpdatedAt, row.UpdatedAt),
                    cancellationToken);
            },
            cancellationToken).ConfigureAwait(false);
        return updated == 1;
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (await TryDeleteAsync(id, cancellationToken).ConfigureAwait(false) is { } deleted)
            {
                return deleted;
            }
        }
    }

    // Null when the subscription's destination changed before its lock was taken. Then the wrong destination is locked, and
    // taking the right one as well could deadlock with a claim, which takes them in key order. So the caller starts again.
    private async Task<bool?> TryDeleteAsync(Guid id, CancellationToken cancellationToken) =>
        await InTenantTransactionAsync<bool?>(
            async (context, tenantId) =>
            {
                var key = await Live(context, tenantId).Where(s => s.Id == id).Select(s => s.DestinationKey)
                    .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                if (key is null)
                {
                    return false;
                }

                // The order matters: the destination's health row first, as every claim and circuit report takes it, so none
                // of them works on these deliveries meanwhile; then the subscription, so two deletes take turns; then the
                // deliveries. The subscription's lock does not block the foreign key check of an event being accepted,
                // which could otherwise deadlock with the last step.
                await context.Database.ExecuteSqlAsync(
                    $"SELECT 1 FROM destination_health WITH (UPDLOCK, ROWLOCK) WHERE tenant_id = {tenantId} AND destination_key = {key}",
                    cancellationToken).ConfigureAwait(false);
                var live = await context.Subscriptions.FromSql(
                    $"SELECT * FROM subscriptions WITH (UPDLOCK, ROWLOCK) WHERE tenant_id = {tenantId} AND id = {id} AND destination_key = {key} AND deleted_at IS NULL")
                    .AsNoTracking()
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (live.Count == 0)
                {
                    return null;
                }

                await context.Database.ExecuteSqlRawAsync(CancelDeliveriesSql, [tenantId, id], cancellationToken).ConfigureAwait(false);
                await context.Database.ExecuteSqlAsync(
                    $"UPDATE subscriptions SET deleted_at = CAST(SYSUTCDATETIME() AS datetimeoffset(6)) WHERE tenant_id = {tenantId} AND id = {id}",
                    cancellationToken).ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);

    // The last guard before the table, so a secret pasted in a name's place is never written. The message does not repeat it.
    private static void ThrowIfNotStorable(Subscription subscription)
    {
        if (SigningSecretReference.Problem(subscription.SigningSecretRefs) is { } problem)
        {
            throw new ArgumentException(problem, nameof(subscription));
        }
    }

    private static IQueryable<SubscriptionRow> Live(HookRDbContext context, string tenantId) =>
        context.Subscriptions.AsNoTracking().Where(s => s.TenantId == tenantId && s.DeletedAt == null);

    // Sorted here, because SQL Server orders a uniqueidentifier by its last bytes and PostgreSQL by its first.
    private static async Task<IReadOnlyList<Subscription>> ListAsync(IQueryable<SubscriptionRow> query, CancellationToken cancellationToken)
    {
        var rows = await query.ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.OrderBy(row => row.Id).Select(row => row.ToSubscription())];
    }

    private async Task<T> InTenantTransactionAsync<T>(Func<HookRDbContext, string, Task<T>> work, CancellationToken cancellationToken)
    {
        var tenant = await tenantResolver.ResolveAsync(cancellationToken).ConfigureAwait(false);
        var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (context.ConfigureAwait(false))
        {
            var transaction = await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                await TenantScope.SetAsync(context, tenant.TenantId, cancellationToken).ConfigureAwait(false);
                var result = await work(context, tenant.TenantId).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return result;
            }
        }
    }
}
