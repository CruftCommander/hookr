using HookR.Core.Delivery;
using HookR.Core.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HookR.AspNetCore;

/// <summary>
/// Ends deliveries that no claim will take (card P-08): one pass at startup, then one every sweep interval. A full pass
/// is followed by another at once, so a backlog clears without waiting. A pass that failed is logged and tried again
/// after the interval, so one bad pass never stops the sweep.
/// </summary>
internal sealed partial class OutboxSweepService(
    IOutboxSweepStore store,
    IOptions<DispatcherOptions> options,
    TimeProvider timeProvider,
    ILogger<OutboxSweepService> logger) : BackgroundService
{
    /// <summary>The most rows one pass ends, so its transaction stays short.</summary>
    public const int BatchSize = 500;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = true;
            try
            {
                var result = await store.SweepAsync(BatchSize, stoppingToken).ConfigureAwait(false);
                if (result.Total > 0)
                {
                    PassCompleted(logger, result.DeadLettered, result.Cancelled);
                    wait = result.Total < BatchSize;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                PassFailed(logger, exception);
            }

            if (wait)
            {
                try
                {
                    await Task.Delay(options.Value.SweepInterval, timeProvider, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    [LoggerMessage(EventId = 2003, Level = LogLevel.Information,
        Message = "Sweep pass: dead-lettered {DeadLettered} past their maximum age, cancelled {Cancelled} of deleted subscriptions")]
    private static partial void PassCompleted(ILogger logger, int deadLettered, int cancelled);

    [LoggerMessage(EventId = 2004, Level = LogLevel.Error, Message = "Sweep pass failed; retrying after the sweep interval")]
    private static partial void PassFailed(ILogger logger, Exception exception);
}
