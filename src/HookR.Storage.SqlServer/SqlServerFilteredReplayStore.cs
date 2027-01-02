using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Routing;
using HookR.Core.Storage;
using HookR.Storage.SqlServer.Entities;
using Microsoft.EntityFrameworkCore;

namespace HookR.Storage.SqlServer;

/// <summary>
/// <see cref="IFilteredReplayStore"/> on SQL Server (card P-19). The count and the replay share one search, so a dry run
/// counts exactly what a replay would write. The matches are read as a stream, and only as many as one replay may write
/// are kept. No payload is ever read.
/// </summary>
public sealed class SqlServerFilteredReplayStore(IDbContextFactory<HookRDbContext> contextFactory, ITenantDatabaseResolver tenantResolver)
    : IFilteredReplayStore
{
    /// <inheritdoc />
    public Task<FilteredReplayResult> CountAsync(ReplayFilter filter, CancellationToken cancellationToken) =>
        RunAsync(filter, replayId: null, maxDeliveries: 0, cancellationToken);

    /// <inheritdoc />
    public Task<FilteredReplayResult> ReplayAsync(ReplayFilter filter, Guid replayId, int maxDeliveries, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDeliveries);
        return RunAsync(filter, replayId, maxDeliveries, cancellationToken);
    }

    private async Task<FilteredReplayResult> RunAsync(ReplayFilter filter, Guid? replayId, int maxDeliveries, CancellationToken cancellationToken)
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

                var live = context.Subscriptions.AsNoTracking().Where(s => s.TenantId == tenant.TenantId && s.DeletedAt == null);
                var events = Events(context, tenant.TenantId, filter);
                IAsyncEnumerable<Target> targets;
                if (filter.SubscriptionId is { } subscriptionId)
                {
                    var row = await live.SingleOrDefaultAsync(s => s.Id == subscriptionId, cancellationToken).ConfigureAwait(false);
                    if (row is null)
                    {
                        return new FilteredReplayResult(FilteredReplayStatus.SubscriptionNotFound, 0);
                    }

                    targets = Matching(events, row.ToSubscription());
                }
                else
                {
                    targets = AlreadySent(context, tenant.TenantId, events, live).AsAsyncEnumerable();
                }

                var count = 0;
                var kept = new List<Target>();
                await foreach (var target in targets.WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    if (++count <= maxDeliveries)
                    {
                        kept.Add(target);
                    }
                }

                if (replayId is null || count > maxDeliveries)
                {
                    return new FilteredReplayResult(replayId is null ? FilteredReplayStatus.Counted : FilteredReplayStatus.TooMany, count);
                }

                context.OutboxDeliveries.AddRange(kept.Select(target => new OutboxDeliveryRow
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant.TenantId,
                    InboxEventId = target.EventId,
                    SubscriptionId = target.SubscriptionId,
                    State = DeliveryState.Pending,
                    IdempotencyKey = target.EventId.ToString(),
                    ReplayId = replayId,
                }));
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new FilteredReplayResult(FilteredReplayStatus.Replayed, count);
            }
        }
    }

    // The events the filter names, without the erased ones.
    private static IQueryable<InboxEventRow> Events(HookRDbContext context, string tenantId, ReplayFilter filter)
    {
        var (from, to) = (filter.ReceivedFrom.ToUniversalTime(), filter.ReceivedTo.ToUniversalTime());
        var events = context.InboxEvents.AsNoTracking().Where(e =>
            e.TenantId == tenantId && e.ReceivedAt >= from && e.ReceivedAt < to
            && !context.OutboxDeliveries.Any(d => d.TenantId == tenantId && d.InboxEventId == e.Id && d.State == DeliveryState.Erased));
        if (filter.Source is { } source)
        {
            events = events.Where(e => e.Source == source);
        }

        if (filter.Type is { } type)
        {
            events = events.Where(e => e.CeType == type);
        }

        return events;
    }

    // Matched here and not in SQL, so that a replay and ingest can't disagree about what a pattern means.
    private static IAsyncEnumerable<Target> Matching(IQueryable<InboxEventRow> events, Subscription subscription) => events
        .Where(e => e.Source == subscription.Source)
        .Select(e => new { e.Id, e.CeType, e.CeDataContentType, e.CeExtensions })
        .AsAsyncEnumerable()
        .Where(e => SubscriptionMatcher.Match(
            [subscription],
            subscription.Source,
            e.CeType,
            e.CeDataContentType,
            JsonSerializer.Deserialize<Dictionary<string, string>>(e.CeExtensions)!).Count > 0)
        .Select(e => new Target(e.Id, subscription.Id));

    // The same rule as ReplayTargets, which replays one event: once for each subscription the event went to, except a
    // deleted one and one with a cancelled delivery of it.
    private static IQueryable<Target> AlreadySent(
        HookRDbContext context, string tenantId, IQueryable<InboxEventRow> events, IQueryable<SubscriptionRow> live) => (
            from delivery in context.OutboxDeliveries.AsNoTracking()
            where delivery.TenantId == tenantId
                && events.Any(e => e.Id == delivery.InboxEventId)
                && live.Any(s => s.Id == delivery.SubscriptionId)
                && !context.OutboxDeliveries.Any(d => d.TenantId == tenantId
                    && d.InboxEventId == delivery.InboxEventId
                    && d.SubscriptionId == delivery.SubscriptionId
                    && d.State == DeliveryState.Cancelled)
            select new { delivery.InboxEventId, delivery.SubscriptionId })
        .Distinct()
        .Select(pair => new Target(pair.InboxEventId, pair.SubscriptionId));

    private sealed record Target(Guid EventId, Guid SubscriptionId);
}
