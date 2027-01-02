using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using HookR.Core.Routing;
using HookR.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>The dead-letter alarm (card P-21), on a scripted store and a fake clock.</summary>
public sealed class DeadLetterMonitorTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Crossing_the_threshold_logs_once_and_again_only_after_the_count_came_back_down()
    {
        await using var run = await Run.StartAsync(threshold: 2, 2, 3, 4, 3, 2, 3, 0, 5);

        run.Gauge.ShouldBe([2, 3, 4, 3, 2, 3, 0, 5]);
        run.Alarms.ShouldBe(
        [
            "3 dead letters, above the alarm threshold of 2. See \"Dead letters above the threshold\" in docs/runbook.md",
            "3 dead letters, above the alarm threshold of 2. See \"Dead letters above the threshold\" in docs/runbook.md",
            "5 dead letters, above the alarm threshold of 2. See \"Dead letters above the threshold\" in docs/runbook.md",
        ]);
        run.Store.Filters.ShouldAllBe(filter => filter == new DeadLetterFilter());
    }

    [Fact]
    public async Task The_first_dead_letter_raises_the_alarm_by_default()
    {
        await using var run = await Run.StartAsync(threshold: null, 0, 1);

        run.Alarms.ShouldHaveSingleItem().ShouldStartWith("1 dead letters, above the alarm threshold of 0.");
    }

    [Fact]
    public async Task A_count_that_fails_is_logged_and_neither_stops_the_monitor_nor_resets_the_alarm()
    {
        await using var run = await Run.StartAsync(threshold: 0, 1, null, 1, null, 0, 1);

        run.Gauge.ShouldBe([1, 1, 0, 1], "a failed count reports nothing");
        run.Alarms.Count.ShouldBe(2, "the alarm was still up after the first failure");
        run.Logs.Entries.Count(entry => entry.Level == LogLevel.Error && entry.Text.StartsWith("Counting dead letters failed; trying again in a minute", StringComparison.Ordinal))
            .ShouldBe(2);
    }

    [Fact]
    public async Task It_counts_at_startup_and_then_once_a_minute()
    {
        var clock = new SteppingClock();
        var store = new ScriptedStore();
        await using var provider = Build(store, clock, new CapturingLoggerProvider());
        var monitor = provider.GetServices<IHostedService>().OfType<DeadLetterMonitor>().Single();

        await monitor.StartAsync(Ct);
        (await clock.WaitingAsync()).ShouldBe(TimeSpan.FromMinutes(1));
        store.Filters.Count.ShouldBe(1, "the first count is at startup");
        clock.Advance(TimeSpan.FromMinutes(1));
        (await clock.WaitingAsync()).ShouldBe(TimeSpan.FromMinutes(1));
        store.Filters.Count.ShouldBe(2);
        await monitor.StopAsync(Ct);
    }

    [Fact]
    public async Task Stopping_ends_the_monitor_without_an_error_while_it_waits_and_while_it_counts()
    {
        await using (var waiting = await Run.StartAsync(threshold: 0, 0))
        {
            await waiting.Monitor.StopAsync(Ct);
            waiting.Monitor.ExecuteTask!.IsCompletedSuccessfully.ShouldBeTrue();
        }

        var store = new ScriptedStore { Block = true };
        var logs = new CapturingLoggerProvider();
        await using var provider = Build(store, new SteppingClock(), logs);
        var counting = provider.GetServices<IHostedService>().OfType<DeadLetterMonitor>().Single();
        await counting.StartAsync(Ct);
        await store.Blocked.Task.WaitAsync(Patience, Ct);
        await counting.StopAsync(Ct);

        counting.ExecuteTask!.IsCompletedSuccessfully.ShouldBeTrue();
        logs.Entries.ShouldNotContain(entry => entry.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task Startup_refuses_a_threshold_below_zero_and_names_the_setting()
    {
        await using var provider = Build(new ScriptedStore(), new SteppingClock(), new CapturingLoggerProvider(), threshold: -1);

        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate())
            .Message.ShouldBe("HookR:DeadLetters:AlarmThreshold must be zero or more.");
    }

    private static ServiceProvider Build(ScriptedStore store, TimeProvider clock, CapturingLoggerProvider logs, int? threshold = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["HookR:DeadLetters:AlarmThreshold"] = threshold?.ToString(System.Globalization.CultureInfo.InvariantCulture) })
            .Build();
        return new ServiceCollection()
            .AddLogging(logging => logging.AddProvider(logs))
            .AddSingleton(clock)
            .AddSingleton<IDeliveryRecoveryStore>(store)
            .AddHookRDeadLetterMonitor(configuration)
            .BuildServiceProvider();
    }

    /// <summary>One monitor that has played its whole script, one count a minute, and now waits for the next minute.</summary>
    private sealed class Run : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly GaugeListener _gauge;

        private Run(ScriptedStore store, int? threshold)
        {
            Store = store;
            _provider = Build(store, Clock, Logs, threshold);
            _gauge = new GaugeListener(_provider.GetRequiredService<IMeterFactory>());
            Monitor = _provider.GetServices<IHostedService>().OfType<DeadLetterMonitor>().Single();
        }

        public ScriptedStore Store { get; }

        public SteppingClock Clock { get; } = new();

        public CapturingLoggerProvider Logs { get; } = new();

        public DeadLetterMonitor Monitor { get; }

        public IReadOnlyList<long> Gauge => _gauge.Values;

        public IReadOnlyList<string> Alarms => [.. Logs.Entries
            .Where(entry => entry.Level == LogLevel.Error && entry.Text.Contains("dead letters, above", StringComparison.Ordinal))
            .Select(entry => entry.Text.Split(" | ")[0])];

        /// <summary>Starts a monitor and runs it through these counts; null is a count that fails.</summary>
        public static async Task<Run> StartAsync(int? threshold, params int?[] counts)
        {
            var run = new Run(new ScriptedStore(counts), threshold);
            await run.Monitor.StartAsync(Ct);
            await run.Clock.WaitingAsync();
            for (var minute = 1; minute < counts.Length; minute++)
            {
                run.Clock.Advance(DeadLetterMonitor.Interval);
                await run.Clock.WaitingAsync();
            }

            return run;
        }

        public async ValueTask DisposeAsync()
        {
            await Monitor.StopAsync(CancellationToken.None);
            _gauge.Dispose();
            await _provider.DisposeAsync();
        }
    }

    /// <summary>A fake clock that says when something started to wait on it, so a test never advances it too early.</summary>
    private sealed class SteppingClock : FakeTimeProvider
    {
        private readonly Channel<TimeSpan> _waits = Channel.CreateUnbounded<TimeSpan>();

        /// <summary>Returns once the next wait has started, with its length.</summary>
        public Task<TimeSpan> WaitingAsync() => _waits.Reader.ReadAsync(Ct).AsTask().WaitAsync(Patience, Ct);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _waits.Writer.TryWrite(dueTime);
            return timer;
        }
    }

    /// <summary>Answers each count from a script, and then with zero. Null is a count that fails.</summary>
    private sealed class ScriptedStore(params int?[] counts) : IDeliveryRecoveryStore
    {
        private readonly Queue<int?> _counts = new(counts);

        public bool Block { get; init; }

        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<DeadLetterFilter> Filters { get; } = [];

        public async Task<int> CountDeadLettersAsync(DeadLetterFilter filter, CancellationToken cancellationToken)
        {
            Filters.Add(filter);
            if (Block)
            {
                Blocked.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return _counts.TryDequeue(out var count) ? count ?? throw new InvalidOperationException("database unavailable") : 0;
        }

        public Task<ReplayResult> ReplayAsync(Guid eventId, Guid replayId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<int> RequeueAsync(DeadLetterFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}

/// <summary>Keeps every value one host's dead-letter gauge reports.</summary>
internal sealed class GaugeListener : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly ConcurrentQueue<long> _values = new();

    public GaugeListener(IMeterFactory meterFactory)
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Name == DeadLetterMonitor.GaugeName && instrument.Meter.Name == "HookR" && instrument.Meter.Scope == meterFactory)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((_, value, _, _) => _values.Enqueue(value));
        _listener.Start();
    }

    public IReadOnlyList<long> Values => [.. _values];

    public void Dispose() => _listener.Dispose();
}

/// <summary>The alarm in the real host, on the rows of a real PostgreSQL (card P-21).</summary>
[Trait("Category", "Integration")]
[Collection(HostTests.Name)]
public sealed class DeadLetterMonitorHostTests(IngestFixture fixture) : IClassFixture<IngestFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_gauge_equals_the_number_of_dead_lettered_rows_and_the_log_names_the_event()
    {
        await AddDeliveriesAsync(deadLettered: 3, delivered: 2);
        var logs = new CapturingLoggerProvider();
        await using var host = fixture.Create(
            new Dictionary<string, string?> { ["ConnectionStrings:HookR"] = fixture.Database.ConnectionString },
            services => services.AddSingleton<ILoggerProvider>(logs),
            runDispatcher: true);
        var services = host.Services;
        using var gauge = new GaugeListener(services.GetRequiredService<IMeterFactory>());

        // The host's own monitor made its first count as the host started. This one is listened to from its first count.
        var monitor = ActivatorUtilities.CreateInstance<DeadLetterMonitor>(services);
        await monitor.StartAsync(Ct);
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        patience.CancelAfter(TimeSpan.FromSeconds(30));
        while (gauge.Values.Count == 0)
        {
            await Task.Delay(20, patience.Token);
        }

        await monitor.StopAsync(Ct);

        gauge.Values.ShouldAllBe(value => value == 3);
        logs.Entries.ShouldContain(entry => entry.Level == LogLevel.Error && entry.Text.StartsWith("3 dead letters, above the alarm threshold of 0.", StringComparison.Ordinal));
        services.GetServices<IHostedService>().OfType<DeadLetterMonitor>().ShouldHaveSingleItem();
    }

    /// <summary>Stores signed events through the main host, which runs no dispatcher, and ends each one's only delivery.</summary>
    private async Task AddDeliveriesAsync(int deadLettered, int delivered)
    {
        var eventType = "t_" + UniqueToken.New();
        var now = DateTimeOffset.UtcNow;
        await fixture.Subscriptions.CreateAsync(
            new Subscription(
                Guid.CreateVersion7(),
                "github",
                [eventType],
                new Dictionary<string, string>(),
                new SubscriptionDestination(HandlerSink.DestinationKind, JsonSerializer.SerializeToElement(new { name = "audit" })),
                [],
                10,
                TimeSpan.FromHours(24),
                false,
                now,
                now),
            Ct);
        using var client = fixture.Factory.CreateClient();
        for (var i = 0; i < deadLettered + delivered; i++)
        {
            var body = $$"""{"n":"{{UniqueToken.New()}}"}""";
            using var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/github") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Add("X-Hub-Signature-256", Signing.GitHub(fixture.GitHub.Secret, body));
            request.Headers.Add("X-GitHub-Delivery", Guid.NewGuid().ToString());
            request.Headers.Add("X-GitHub-Event", eventType);
            using var response = await client.SendAsync(request, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        }

        await using var connection = new NpgsqlConnection(fixture.Database.MigratorConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            """
            UPDATE outbox_deliveries o SET state = CASE WHEN n.number <= @dead THEN 'DeadLettered' ELSE 'Delivered' END
            FROM (SELECT id, row_number() OVER (ORDER BY id) AS number FROM outbox_deliveries) n
            WHERE n.id = o.id
            """,
            connection);
        command.Parameters.AddWithValue("dead", deadLettered);
        (await command.ExecuteNonQueryAsync(Ct)).ShouldBe(deadLettered + delivered);
    }
}
