using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Routing;
using HookR.Core.Storage;
using HookR.Storage.Postgres;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>
/// The whole path in the real host (card P-09): a signed webhook in, a handler called, the outbox row finished. This host
/// runs the dispatcher on the system clock, because PostgreSQL decides what is due by its own.
/// </summary>
[Trait("Category", "Integration")]
[Collection(HostTests.Name)]
public sealed class HandlerDeliveryTests(IngestFixture fixture) : IClassFixture<IngestFixture>
{
    private const string Leak = "do-not-store-7b1e";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_signed_GitHub_fixture_reaches_its_handler_once_with_the_event_id_as_its_key()
    {
        var eventType = NewEventType();
        var received = new Received();
        await using var host = HostWith(received);
        await CreateAsync(eventType, "audit");

        (await PostAsync(host, eventType, fixture.GitHub.Body, fixture.GitHub.Signature)).ShouldBe(HttpStatusCode.Accepted);

        var row = await FinishedRowAsync(eventType);
        row.State.ShouldBe(nameof(DeliveryState.Delivered));
        row.AttemptCount.ShouldBe(1);
        row.LastErrorCode.ShouldBeNull();
        var call = received.Calls.ShouldHaveSingleItem();
        call.Handler.ShouldBe("audit");
        call.Message.IdempotencyKey.ShouldBe(row.EventId.ToString());
        call.Message.Envelope.Id.ShouldBe(row.EventId);
        call.Message.Envelope.Type.ShouldBe("github." + eventType);
        Encoding.UTF8.GetString(call.Message.Envelope.Data.Span).ShouldBe(fixture.GitHub.Body);
    }

    [Fact]
    public async Task A_handler_that_throws_once_is_called_again_with_the_same_key_and_its_message_is_not_kept()
    {
        var eventType = NewEventType();
        var logs = new CapturingLoggerProvider();
        string? codeAfterFailure = null;
        var received = new Received
        {
            OnCall = async message =>
            {
                if (message.Attempt == 1)
                {
                    throw new InvalidOperationException(Leak);
                }

                codeAfterFailure = (await RowAsync(eventType)).LastErrorCode;
            },
        };
        await using var host = HostWith(received, logs);
        await CreateAsync(eventType, "audit");

        (await PostSignedAsync(host, eventType)).ShouldBe(HttpStatusCode.Accepted);

        var row = await FinishedRowAsync(eventType);
        row.State.ShouldBe(nameof(DeliveryState.Delivered));
        row.AttemptCount.ShouldBe(2);
        codeAfterFailure.ShouldBe("sink_error");
        received.Calls.Select(call => call.Message.Attempt).ShouldBe([1, 2]);
        received.Calls.ShouldAllBe(call => call.Message.IdempotencyKey == row.EventId.ToString());
        logs.Entries.ShouldNotContain(entry => entry.Text.Contains(Leak, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_destination_changed_between_attempts_gets_the_second_attempt()
    {
        var eventType = NewEventType();
        Subscription? subscription = null;
        var received = new Received
        {
            OnCall = async message =>
            {
                if (message.Attempt == 1)
                {
                    (await fixture.Subscriptions.UpdateAsync(subscription! with { Destination = Handler("billing") }, Ct)).ShouldBeTrue();
                    throw new InvalidOperationException("the first destination is down");
                }
            },
        };
        await using var host = HostWith(received);
        subscription = await CreateAsync(eventType, "audit");

        (await PostSignedAsync(host, eventType)).ShouldBe(HttpStatusCode.Accepted);

        (await FinishedRowAsync(eventType)).State.ShouldBe(nameof(DeliveryState.Delivered));
        received.Calls.Select(call => call.Handler).ShouldBe(["audit", "billing"]);
    }

    [Fact]
    public async Task A_kind_this_host_does_not_serve_retries_then_dead_letters_with_no_sink()
    {
        var eventType = NewEventType();
        var received = new Received();
        await using var host = HostWith(received);
        await CreateAsync(eventType, "audit", s => s with
        {
            MaxAttempts = 2,
            Destination = new SubscriptionDestination("kafka", JsonSerializer.SerializeToElement(new { })),
        });

        (await PostSignedAsync(host, eventType)).ShouldBe(HttpStatusCode.Accepted);

        var row = await FinishedRowAsync(eventType);
        row.State.ShouldBe(nameof(DeliveryState.DeadLettered));
        row.AttemptCount.ShouldBe(2);
        row.LastErrorCode.ShouldBe("no_sink");
        received.Calls.ShouldBeEmpty();
    }

    [Fact]
    public void The_host_serves_handlers_HTTP_and_AWS_destinations()
    {
        var services = fixture.Factory.Services;

        services.GetServices<IDestinationSink>().Select(sink => sink.Kind).ShouldBe(["handler", "http", "sns", "sqs"], ignoreOrder: true);
        services.GetServices<IDestinationValidator>().Select(validator => validator.Kind).ShouldBe(["handler", "http", "sns", "sqs"], ignoreOrder: true);
    }

    [Fact]
    public async Task The_host_starts_dispatches_and_stops_cleanly_with_no_subscriptions()
    {
        var logs = new CapturingLoggerProvider();
        var claims = new ClaimCounter();
        await using var host = HostWith(new Received(), logs, services =>
        {
            services.AddSingleton<PostgresOutboxStore>();
            services.AddSingleton<IOutboxStore>(provider => new CountingOutboxStore(provider.GetRequiredService<PostgresOutboxStore>(), claims));
        });
        _ = host.Server;

        await claims.Twice.Task.WaitAsync(Patience, Ct);
        var dispatcher = host.Services.GetServices<IHostedService>().OfType<DispatcherService>().Single();
        await host.Services.GetRequiredService<IHost>().StopAsync(Ct);

        dispatcher.ExecuteTask!.IsCompletedSuccessfully.ShouldBeTrue();
        logs.Entries.ShouldNotContain(entry => entry.Level >= LogLevel.Error);
        logs.Entries.ShouldNotContain(
            entry => entry.Category.StartsWith("Microsoft.EntityFrameworkCore.Database.Command", StringComparison.Ordinal) && entry.Level == LogLevel.Information,
            "the dispatcher polls every second, so a log line for each statement would bury the rest");
    }

    private static string NewEventType() => "t_" + UniqueToken.New();

    private static SubscriptionDestination Handler(string name) => new(HandlerSink.DestinationKind, JsonSerializer.SerializeToElement(new { name }));

    private async Task<Subscription> CreateAsync(string eventType, string handler, Func<Subscription, Subscription>? change = null)
    {
        var now = DateTimeOffset.UtcNow;
        var subscription = new Subscription(
            Guid.CreateVersion7(), "github", [eventType], new Dictionary<string, string>(), Handler(handler), [], 10, TimeSpan.FromHours(24), false, now, now);
        subscription = change?.Invoke(subscription) ?? subscription;
        await fixture.Subscriptions.CreateAsync(subscription, Ct);
        return subscription;
    }

    private WebApplicationFactory<Program> HostWith(Received received, CapturingLoggerProvider? logs = null, Action<IServiceCollection>? configure = null) =>
        fixture.Create(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:HookR"] = fixture.Database.ConnectionString,
                ["HookR:Sources:github:Scheme"] = "github",
                ["HookR:Sources:github:Secrets:0:Value"] = fixture.GitHub.Secret,
                ["HookR:Dispatcher:PollInterval"] = "00:00:00.020",
                ["HookR:Dispatcher:Retry:BaseDelay"] = "00:00:00.010",
                ["HookR:DeadLetters:AlarmThreshold"] = "1000", // these tests leave dead letters in one database on purpose
            },
            services =>
            {
                services.AddSingleton(TimeProvider.System);
                services.AddSingleton(received);
                services.AddHookRHandler<AuditHandler>("audit");
                services.AddHookRHandler<BillingHandler>("billing");
                if (logs is not null)
                {
                    services.AddSingleton<ILoggerProvider>(logs);
                }

                configure?.Invoke(services);
            },
            runDispatcher: true);

    private Task<HttpStatusCode> PostSignedAsync(WebApplicationFactory<Program> host, string eventType)
    {
        var body = $$"""{"n":"{{UniqueToken.New()}}"}""";
        return PostAsync(host, eventType, body, Signing.GitHub(fixture.GitHub.Secret, body));
    }

    private static async Task<HttpStatusCode> PostAsync(WebApplicationFactory<Program> host, string eventType, string body, string signature)
    {
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/github") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Hub-Signature-256", signature);
        request.Headers.Add("X-GitHub-Delivery", Guid.NewGuid().ToString());
        request.Headers.Add("X-GitHub-Event", eventType);
        using var response = await client.SendAsync(request, Ct);
        return response.StatusCode;
    }

    private async Task<DeliveryRow> FinishedRowAsync(string eventType)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(Patience);
        while (true)
        {
            var row = await RowAsync(eventType);
            if (row.State is nameof(DeliveryState.Delivered) or nameof(DeliveryState.DeadLettered))
            {
                return row;
            }

            await Task.Delay(20, timeout.Token);
        }
    }

    private async Task<DeliveryRow> RowAsync(string eventType)
    {
        await using var connection = new NpgsqlConnection(fixture.Database.MigratorConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            """
            SELECT e.id, o.state, o.attempt_count, o.last_error_code
            FROM outbox_deliveries o JOIN inbox_events e ON e.id = o.inbox_event_id
            WHERE e.ce_type = @type
            """,
            connection);
        command.Parameters.AddWithValue("type", "github." + eventType);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        (await reader.ReadAsync(Ct)).ShouldBeTrue();
        var row = new DeliveryRow(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), await reader.IsDBNullAsync(3, Ct) ? null : reader.GetString(3));
        (await reader.ReadAsync(Ct)).ShouldBeFalse("one subscription matched, so there is one row");
        return row;
    }

    private sealed record DeliveryRow(Guid EventId, string State, int AttemptCount, string? LastErrorCode);

    /// <summary>What the handlers of one host were called with.</summary>
    private sealed class Received
    {
        private readonly ConcurrentQueue<(string Handler, DestinationMessage Message)> _calls = new();

        public Func<DestinationMessage, Task>? OnCall { get; init; }

        public IReadOnlyList<(string Handler, DestinationMessage Message)> Calls => [.. _calls];

        public Task AddAsync(string handler, DestinationMessage message)
        {
            _calls.Enqueue((handler, message));
            return OnCall?.Invoke(message) ?? Task.CompletedTask;
        }
    }

    private sealed class AuditHandler(Received received) : IWebhookHandler
    {
        public Task HandleAsync(DestinationMessage message, CancellationToken cancellationToken) => received.AddAsync("audit", message);
    }

    private sealed class BillingHandler(Received received) : IWebhookHandler
    {
        public Task HandleAsync(DestinationMessage message, CancellationToken cancellationToken) => received.AddAsync("billing", message);
    }

    private sealed class ClaimCounter
    {
        private int _count;

        public TaskCompletionSource Twice { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Add()
        {
            if (Interlocked.Increment(ref _count) == 2)
            {
                Twice.TrySetResult();
            }
        }
    }

    /// <summary>The real store, counting the claims that came back.</summary>
    private sealed class CountingOutboxStore(PostgresOutboxStore inner, ClaimCounter claims) : IOutboxStore
    {
        public async Task<IReadOnlyList<OutboxDelivery>> ClaimAsync(int maxCount, TimeSpan lease, int defaultMaxConcurrency, CancellationToken cancellationToken)
        {
            var claimed = await inner.ClaimAsync(maxCount, lease, defaultMaxConcurrency, cancellationToken);
            claims.Add();
            return claimed;
        }

        public Task<bool> CompleteAsync(Guid deliveryId, Guid claimToken, DeliveryOutcome outcome, CancellationToken cancellationToken) =>
            inner.CompleteAsync(deliveryId, claimToken, outcome, cancellationToken);

        public Task<DestinationHealth> ReportOutcomeAsync(CircuitReport report, CircuitOptions options, Random random, CancellationToken cancellationToken) =>
            inner.ReportOutcomeAsync(report, options, random, cancellationToken);
    }
}
