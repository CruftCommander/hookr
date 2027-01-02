using System.Diagnostics.Metrics;
using HookR.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HookR.AspNetCore;

/// <summary>Registers the dead-letter alarm (card P-21).</summary>
public static class HookRDeadLetterExtensions
{
    /// <summary>
    /// Adds the service that counts dead letters once a minute, and binds its alarm threshold from
    /// <c>HookR:DeadLetters:AlarmThreshold</c>, validated at startup. The host must also register an
    /// <see cref="IDeliveryRecoveryStore"/>.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="configuration">The host's configuration.</param>
    /// <returns>The same services.</returns>
    public static IServiceCollection AddHookRDeadLetterMonitor(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.AddOptions<DeadLetterMonitorOptions>()
            .Bind(configuration.GetSection(DeadLetterMonitorOptions.SectionName))
            .Validate(
                options => options.AlarmThreshold >= 0,
                $"{DeadLetterMonitorOptions.SectionName}:{nameof(DeadLetterMonitorOptions.AlarmThreshold)} must be zero or more.")
            .ValidateOnStart();
        services.AddHostedService<DeadLetterMonitor>();
        return services;
    }
}

/// <summary>
/// Counts the dead letters at startup and then once a minute, reports the count as the gauge <see cref="GaugeName"/>, and
/// logs one error when it goes above the threshold. It logs the next one only after a count at or below the threshold. A
/// count that failed is logged and tried again a minute later; it reports nothing and leaves the alarm as it was.
/// <para>
/// Every instance counts the same rows, so whatever reads the gauge must take the highest value and not the sum, and each
/// instance logs its own error.
/// </para>
/// </summary>
internal sealed partial class DeadLetterMonitor : BackgroundService
{
    public const string GaugeName = "hookr.dead_letters";

    /// <summary>The name of the log event an alarm watches. Changing it breaks that alarm.</summary>
    public const string AlarmEventName = "DeadLettersAboveThreshold";

    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly IDeliveryRecoveryStore _store;
    private readonly int _threshold;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DeadLetterMonitor> _logger;
    private readonly Gauge<long> _gauge;
    private bool _alarmed;

    public DeadLetterMonitor(
        IDeliveryRecoveryStore store,
        IOptions<DeadLetterMonitorOptions> options,
        IMeterFactory meterFactory,
        TimeProvider timeProvider,
        ILogger<DeadLetterMonitor> logger)
    {
        _store = store;
        _threshold = options.Value.AlarmThreshold;
        _timeProvider = timeProvider;
        _logger = logger;
        _gauge = meterFactory.Create(IngestMetrics.MeterName).CreateGauge<long>(
            GaugeName,
            unit: "{delivery}",
            description: "Dead-lettered deliveries waiting for a person. Every instance reports the same total, so take the highest value, not the sum.");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            try
            {
                var count = await _store.CountDeadLettersAsync(new DeadLetterFilter(), stoppingToken).ConfigureAwait(false);
                _gauge.Record(count);
                var above = count > _threshold;
                if (above && !_alarmed)
                {
                    AboveThreshold(_logger, count, _threshold);
                }

                _alarmed = above;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                CountFailed(_logger, exception);
            }

            try
            {
                await Task.Delay(Interval, _timeProvider, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    [LoggerMessage(EventId = 2005, EventName = AlarmEventName, Level = LogLevel.Error,
        Message = "{Count} dead letters, above the alarm threshold of {Threshold}. See \"Dead letters above the threshold\" in docs/runbook.md")]
    private static partial void AboveThreshold(ILogger logger, int count, int threshold);

    [LoggerMessage(EventId = 2006, Level = LogLevel.Error, Message = "Counting dead letters failed; trying again in a minute")]
    private static partial void CountFailed(ILogger logger, Exception exception);
}
