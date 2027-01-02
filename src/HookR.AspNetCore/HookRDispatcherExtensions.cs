using HookR.Core.Delivery;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HookR.AspNetCore;

/// <summary>Registers the background dispatcher (card M4-02) and its maximum-age sweep (card P-08).</summary>
public static class HookRDispatcherExtensions
{
    /// <summary>
    /// Adds the dispatcher and the sweep, and binds <see cref="DispatcherOptions"/> from <c>HookR:Dispatcher</c>,
    /// validated at startup, so a lease shorter than the attempt timeout plus 30 seconds fails the deploy. The host must
    /// also register an <see cref="Core.Storage.IOutboxStore"/>, an <see cref="Core.Storage.IOutboxSweepStore"/>, and an
    /// <see cref="IDeliverySink"/>.
    /// </summary>
    public static IServiceCollection AddHookRDispatcher(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton(TimeProvider.System);
        var section = configuration.GetSection(DispatcherOptions.SectionName);
        var options = services.AddOptions<DispatcherOptions>().Bind(section).ValidateOnStart();

        // Binding ignores a name it doesn't know, so a limit set here would silently do nothing (card P-09b).
        foreach (var removed in new[] { "Retry:MaxAttempts", "Retry:MaxAge" })
        {
            options.Validate(
                _ => !section.GetSection(removed).Exists(),
                $"{DispatcherOptions.SectionName}:{removed} is no longer a setting. Each subscription sets its own. Remove it from the configuration.");
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<DispatcherOptions>, DispatcherOptionsValidator>());
        services.TryAddSingleton(provider => new Dispatcher(
            provider.GetRequiredService<Core.Storage.IOutboxStore>(),
            provider.GetRequiredService<IDeliverySink>(),
            provider.GetRequiredService<IOptions<DispatcherOptions>>().Value,
            provider.GetRequiredService<TimeProvider>()));
        services.AddHostedService<DispatcherService>();
        services.AddHostedService<OutboxSweepService>();
        return services;
    }
}

/// <summary>Adapts <see cref="DispatcherOptions.Validate"/> to options validation.</summary>
internal sealed class DispatcherOptionsValidator : IValidateOptions<DispatcherOptions>
{
    public ValidateOptionsResult Validate(string? name, DispatcherOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = options.Validate();
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

/// <summary>
/// Runs claim-and-attempt passes until the host stops. A pass that claimed nothing waits the poll interval; a pass
/// that failed (the database is down, say) is logged and retried after the same wait, so one bad pass never stops
/// delivery.
/// </summary>
internal sealed partial class DispatcherService(
    Dispatcher dispatcher,
    IOptions<DispatcherOptions> options,
    TimeProvider timeProvider,
    ILogger<DispatcherService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = true;
            try
            {
                var summary = await dispatcher.RunOnceAsync(stoppingToken).ConfigureAwait(false);
                if (summary.Claimed > 0)
                {
                    PassCompleted(logger, summary.Claimed, summary.Delivered, summary.Retrying, summary.LeasesLost);
                    wait = false;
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
                    await Task.Delay(options.Value.PollInterval, timeProvider, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    [LoggerMessage(EventId = 2001, Level = LogLevel.Information,
        Message = "Dispatch pass: claimed {Claimed}, delivered {Delivered}, retrying {Retrying}, leases lost {LeasesLost}")]
    private static partial void PassCompleted(ILogger logger, int claimed, int delivered, int retrying, int leasesLost);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Error, Message = "Dispatch pass failed; retrying after the poll interval")]
    private static partial void PassFailed(ILogger logger, Exception exception);
}
