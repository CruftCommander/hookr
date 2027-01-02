using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Envelope;
using HookR.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace HookR.Storage.SqlServer;

/// <summary>
/// <see cref="IDeliveryContentReader"/> on SQL Server (card P-09). One statement reads the event and its subscription, so the
/// two are from the same moment.
/// </summary>
public sealed class SqlServerDeliveryContentReader(IDbContextFactory<HookRDbContext> contextFactory, ITenantDatabaseResolver tenantResolver)
    : IDeliveryContentReader
{
    /// <inheritdoc />
    public async Task<DestinationMessage?> ReadAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        var tenant = await tenantResolver.ResolveAsync(cancellationToken).ConfigureAwait(false);
        var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (context.ConfigureAwait(false))
        {
            var transaction = await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                await TenantScope.SetAsync(context, tenant.TenantId, cancellationToken).ConfigureAwait(false);
                var content = await (
                    from inboxEvent in context.InboxEvents.AsNoTracking()
                    from row in context.Subscriptions.AsNoTracking()
                    where inboxEvent.TenantId == tenant.TenantId && inboxEvent.Id == delivery.InboxEventId
                        && row.TenantId == tenant.TenantId && row.Id == delivery.SubscriptionId
                        && row.DeletedAt == null
                    select new { Event = inboxEvent, Subscription = row })
                    .SingleOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                if (content is null)
                {
                    return null;
                }

                var envelope = new CloudEventEnvelope(
                    content.Event.Id,
                    content.Event.Source,
                    content.Event.CeType,
                    content.Event.CeTime,
                    content.Event.CeDataContentType,
                    content.Event.CeSubject,
                    JsonSerializer.Deserialize<Dictionary<string, string>>(content.Event.CeExtensions)!,
                    content.Event.Payload);
                var subscription = content.Subscription.ToSubscription();
                return new DestinationMessage(
                    envelope,
                    subscription.Destination,
                    subscription.SigningSecretRefs,
                    delivery.IdempotencyKey,
                    delivery.AttemptCount);
            }
        }
    }
}
