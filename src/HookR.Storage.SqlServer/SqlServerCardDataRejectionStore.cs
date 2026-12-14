using HookR.Core.Storage;
using HookR.Storage.SqlServer.Entities;
using Microsoft.EntityFrameworkCore;

namespace HookR.Storage.SqlServer;

/// <summary><see cref="ICardDataRejectionStore"/> on SQL Server: one row, in a transaction that sets the tenant first.</summary>
public sealed class SqlServerCardDataRejectionStore(IDbContextFactory<HookRDbContext> contextFactory, ITenantDatabaseResolver tenantResolver)
    : ICardDataRejectionStore
{
    /// <inheritdoc />
    public async Task RecordAsync(CardDataRejection rejection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rejection);

        var tenant = await tenantResolver.ResolveAsync(cancellationToken).ConfigureAwait(false);
        var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (context.ConfigureAwait(false))
        {
            var transaction = await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                await TenantScope.SetAsync(context, tenant.TenantId, cancellationToken).ConfigureAwait(false);
                context.CardDataRejections.Add(new CardDataRejectionRow
                {
                    Id = rejection.Id,
                    TenantId = tenant.TenantId,
                    Source = rejection.Source,
                    EventId = rejection.EventId,
                    DedupKey = rejection.DedupKey,
                    MatchedFieldPath = rejection.MatchedFieldPath,
                    ReasonCode = rejection.ReasonCode,
                    RejectedAt = rejection.RejectedAt.ToUniversalTime(),
                });
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
