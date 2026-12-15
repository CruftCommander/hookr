using HookR.Core.Delivery;
using HookR.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>The dispatcher's startup validation and background loop (card M4-02).</summary>
public sealed class DispatcherRegistrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Startup_fails_when_the_lease_is_shorter_than_the_attempt_timeout_plus_30_seconds()
    {
        var error = Should.Throw<OptionsValidationException>(() => ValidateStartup(new Dictionary<string, string?>
        {
            ["HookR:Dispatcher:AttemptTimeout"] = "00:00:30",
            ["HookR:Dispatcher:Lease"] = "00:00:59",
        }));

        error.Message.ShouldContain("HookR:Dispatcher:Lease (00:00:59) must be at least AttemptTimeout (00:00:30) plus 30 seconds");
    }

    [Fact]
    public void Startup_passes_with_a_lease_of_the_timeout_plus_30_seconds() =>
        Should.NotThrow(() => ValidateStartup(new Dictionary<string, string?>
        {
            ["HookR:Dispatcher:AttemptTimeout"] = "00:00:30",
            ["HookR:Dispatcher:Lease"] = "00:01:00",
        }));

    [Fact]
    public void Startup_fails_for_an_invalid_retry_policy_and_names_the_setting()
    {
        var error = Should.Throw<OptionsValidationException>(() => ValidateStartup(new Dictionary<string, string?>
        {
            ["HookR:Dispatcher:Retry:MaxAttempts"] = "0",
            ["HookR:Dispatcher:Retry:MaxAge"] = "1.00:00:00",
        }));

        error.Message.ShouldContain("HookR:Dispatcher:Retry:MaxAttempts must be at least 1.");
        error.Message.ShouldNotContain("MaxAge");
    }

    [Fact]
    public void The_registration_builds_a_dispatcher_and_the_background_service()
    {
        using var provider = Build(new Dictionary<string, string?>(), new QueueStore(), new CountingSink());

        provider.GetRequiredService<Dispatcher>().ShouldNotBeNull();
        provider.GetServices<IHostedService>().ShouldContain(service => service is DispatcherService);
    }

    [Fact]
    public async Task The_service_delivers_claimed_rows_until_stopped()
    {
        var store = new QueueStore();
        store.Enqueue(3);
        var sink = new CountingSink();
        var logs = new CapturingLoggerProvider();
        using var provider = Build(new Dictionary<string, string?> { ["HookR:Dispatcher:PollInterval"] = "00:00:00.010" }, store, sink, logs);
        var service = provider.GetServices<IHostedService>().OfType<DispatcherService>().Single();

        await service.StartAsync(Ct);
        await store.Drained.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await service.StopAsync(Ct);

        sink.Count.ShouldBe(3);
        store.Completed.ShouldBe(3);
        logs.Entries.ShouldContain(entry => entry.Text.StartsWith("Dispatch pass: claimed 3, delivered 3, retrying 0, leases lost 0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_pass_is_logged_and_the_service_keeps_running()
    {
        var store = new QueueStore { FailNextClaims = 2 };
        store.Enqueue(1);
        var sink = new CountingSink();
        var logs = new CapturingLoggerProvider();
        using var provider = Build(new Dictionary<string, string?> { ["HookR:Dispatcher:PollInterval"] = "00:00:00.010" }, store, sink, logs);
        var service = provider.GetServices<IHostedService>().OfType<DispatcherService>().Single();

        await service.StartAsync(Ct);
        await store.Drained.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await service.StopAsync(Ct);

        store.FailedClaims.ShouldBe(2);
        logs.Entries.Count(entry => entry.Level == LogLevel.Error && entry.Text.StartsWith("Dispatch pass failed", StringComparison.Ordinal)).ShouldBe(2);
        sink.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Stopping_mid_attempt_ends_the_service_without_an_error()
    {
        var store = new QueueStore();
        store.Enqueue(1);
        var sink = new CountingSink { Block = true };
        using var provider = Build(new Dictionary<string, string?>(), store, sink);
        var service = provider.GetServices<IHostedService>().OfType<DispatcherService>().Single();

        await service.StartAsync(Ct);
        await sink.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await service.StopAsync(Ct);

        store.Completed.ShouldBe(0);
        service.ExecuteTask!.IsCompletedSuccessfully.ShouldBeTrue();
    }

    private static void ValidateStartup(IDictionary<string, string?> settings)
    {
        using var provider = Build(settings, new QueueStore(), new CountingSink());
        provider.GetRequiredService<IStartupValidator>().Validate();
    }

    private static ServiceProvider Build(IDictionary<string, string?> settings, IOutboxStore store, IDeliverySink sink, CapturingLoggerProvider? logs = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(logs ?? new CapturingLoggerProvider()));
        services.AddSingleton(store);
        services.AddSingleton(sink);
        services.AddHookRDispatcher(configuration);
        return services.BuildServiceProvider();
    }

    private sealed class CountingSink : IDeliverySink
    {
        private int _count;

        public bool Block { get; init; }

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Count => _count;

        public async Task<DeliveryAttemptResult> DeliverAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            Started.TrySetResult();
            if (Block)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return DeliveryAttemptResult.Success;
        }
    }

    private sealed class QueueStore : IOutboxStore
    {
        private static readonly DateTimeOffset FarFuture = new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);

        private readonly Queue<OutboxDelivery> _due = new();
        private int _completed;
        private int _enqueued;

        public int FailNextClaims { get; set; }

        public int FailedClaims { get; private set; }

        public int Completed => _completed;

        public TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Enqueue(int count)
        {
            _enqueued += count;
            for (var i = 0; i < count; i++)
            {
                // Written "in the future" by a fixed date, so the real clock these service tests run on never puts the row
                // past its maximum age (M4-03) and every row reaches the sink.
                _due.Enqueue(new OutboxDelivery(
                    Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), DeliveryState.Leased, 1, FarFuture,
                    FarFuture, Guid.NewGuid(), "key", null, FarFuture, null));
            }
        }

        public Task<IReadOnlyList<OutboxDelivery>> ClaimAsync(int maxCount, TimeSpan lease, int defaultMaxConcurrency, CancellationToken cancellationToken)
        {
            lock (_due)
            {
                if (FailNextClaims > 0)
                {
                    FailNextClaims--;
                    FailedClaims++;
                    throw new InvalidOperationException("database unavailable");
                }

                var batch = new List<OutboxDelivery>();
                while (batch.Count < maxCount && _due.TryDequeue(out var next))
                {
                    batch.Add(next);
                }

                return Task.FromResult<IReadOnlyList<OutboxDelivery>>(batch);
            }
        }

            public Task<DestinationHealth> ReportOutcomeAsync(CircuitReport report, CircuitOptions options, Random random, CancellationToken cancellationToken) =>
            Task.FromResult(DestinationHealth.New(DestinationCircuit.KeyFor(report.SubscriptionId), FarFuture));

    public Task<bool> CompleteAsync(Guid deliveryId, Guid claimToken, DeliveryOutcome outcome, CancellationToken cancellationToken)
        {
            lock (_due)
            {
                _completed++;
                if (_completed == _enqueued)
                {
                    Drained.TrySetResult();
                }
            }

            return Task.FromResult(true);
        }
    }
}
