using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Storage;
using HookR.Storage.SqlServer.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace HookR.Storage.SqlServer;

/// <summary>
/// <see cref="IInboxStore"/> on SQL Server. One transaction sets the tenant, inserts the inbox row, then inserts one
/// erasure-index row per subject key and one outbox row per subscription; a violation of either dedup index rolls it all back and reports a duplicate.
/// </summary>
public sealed class SqlServerInboxStore(IDbContextFactory<HookRDbContext> contextFactory, ITenantDatabaseResolver tenantResolver)
    : IInboxStore
{
    // 2601: duplicate key in a unique index; 2627: in a unique constraint. SqlException carries no constraint name, so
    // the message is matched for the dedup index; a primary-key clash (pk_inbox_events) is a caller bug and surfaces.
    private const int DuplicateKeyInUniqueIndex = 2601;
    private const int DuplicateKeyInUniqueConstraint = 2627;

    /// <inheritdoc />
    public async Task<AcceptResult> AcceptAsync(
        InboxEvent inboxEvent,
        IReadOnlyList<Guid> subscriptionIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inboxEvent);
        ArgumentNullException.ThrowIfNull(subscriptionIds);

        var tenant = await tenantResolver.ResolveAsync(cancellationToken).ConfigureAwait(false);
        var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (context.ConfigureAwait(false))
        {
            var transaction = await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                await TenantScope.SetAsync(context, tenant.TenantId, cancellationToken).ConfigureAwait(false);

                context.InboxEvents.Add(ToRow(inboxEvent, tenant.TenantId));
                try
                {
                    await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (DbUpdateException exception) when (IsDuplicate(exception))
                {
                    await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return AcceptResult.Duplicate;
                }

                // Written after the inbox row, so their foreign keys hold; the idempotency key at ingest is the event id.
                foreach (var subjectKey in inboxEvent.SubjectKeys)
                {
                    context.SubjectKeys.Add(new SubjectKeyRow
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = tenant.TenantId,
                        InboxEventId = inboxEvent.Id,
                        KeyHmac = subjectKey.Hmac.ToArray(),
                        KeyVersion = subjectKey.KeyVersion,
                    });
                }

                foreach (var subscriptionId in subscriptionIds)
                {
                    context.OutboxDeliveries.Add(new OutboxDeliveryRow
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = tenant.TenantId,
                        InboxEventId = inboxEvent.Id,
                        SubscriptionId = subscriptionId,
                        State = DeliveryState.Pending,
                        IdempotencyKey = inboxEvent.Id.ToString(),
                    });
                }

                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return AcceptResult.Accepted;
            }
        }
    }

    private static bool IsDuplicate(DbUpdateException exception) =>
        exception.InnerException is SqlException { Number: DuplicateKeyInUniqueIndex or DuplicateKeyInUniqueConstraint } sql
        && (sql.Message.Contains($"'{HookRDbContext.DedupIndexName}'", StringComparison.Ordinal)
            || sql.Message.Contains($"'{HookRDbContext.SecondaryDedupIndexName}'", StringComparison.Ordinal));

    private static InboxEventRow ToRow(InboxEvent inboxEvent, string tenantId) => new()
    {
        Id = inboxEvent.Id,
        TenantId = tenantId,
        Source = inboxEvent.Source,
        DedupKey = inboxEvent.DedupKey,
        SecondaryDedupKey = inboxEvent.SecondaryDedupKey,
        BodySha256 = inboxEvent.BodySha256.ToArray(),
        ReceivedAt = inboxEvent.ReceivedAt.ToUniversalTime(),
        EnvelopeVersion = inboxEvent.EnvelopeVersion,
        CeType = inboxEvent.Type,
        CeSubject = inboxEvent.Subject,
        CeTime = inboxEvent.Time.ToUniversalTime(),
        CeDataContentType = inboxEvent.DataContentType,
        CeExtensions = JsonSerializer.Serialize(inboxEvent.Extensions),
        Payload = inboxEvent.Payload.ToArray(),
    };
}
