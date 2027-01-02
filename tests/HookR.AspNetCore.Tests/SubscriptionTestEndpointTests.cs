using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Routing;
using HookR.Core.Storage;
using HookR.Core.Verification;
using HookR.Sinks.Http;
using HookR.Sinks.Http.Tests;
using HookR.Verifiers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>How a test send (card P-17) treats each result of an attempt, with a sink that does what the test says.</summary>
public sealed class SubscriptionTestEndpointTests
{
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(7);

    private readonly FakeTimeProvider _clock = new(IngestFixture.Now);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task It_sends_a_fixed_event_with_a_new_id_to_the_subscription_as_it_is_now()
    {
        var sink = new SpySink((_, _) =>
        {
            _clock.Advance(TimeSpan.FromMilliseconds(250));
            return Task.FromResult(DeliveryAttemptResult.Success);
        });
        var subscription = Subscription() with { Paused = true };

        (await SendAsync(sink, subscription)).ShouldBe(new SubscriptionTestResponse(true, null, 250));
        await SendAsync(sink, subscription);

        var (first, second) = (sink.Messages[0], sink.Messages[1]);
        first.Envelope.Type.ShouldBe("hookr.test");
        first.Envelope.Source.ShouldBe("/hooks/github");
        first.Envelope.Time.ShouldBe(IngestFixture.Now);
        first.IdempotencyKey.ShouldBe(first.Envelope.Id.ToString());
        first.Envelope.Id.Version.ShouldBe(7);
        first.Destination.ShouldBe(subscription.Destination);
        first.SigningSecretRefs.ShouldBe(["config:orders-2027"]);
        first.Attempt.ShouldBe(1);
        Encoding.UTF8.GetString(first.Envelope.Data.Span).ShouldBe("""{"message":"A test event from HookR. Nothing happened, and there is nothing to do."}""");
        second.Envelope.Id.ShouldNotBe(first.Envelope.Id);
        second.Envelope.Data.ToArray().ShouldBe(first.Envelope.Data.ToArray());
    }

    [Fact]
    public async Task An_attempt_that_runs_too_long_is_stopped_at_the_dispatchers_own_limit()
    {
        var sink = new SpySink(async (_, token) =>
        {
            _clock.Advance(AttemptTimeout);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return DeliveryAttemptResult.Success;
        });

        (await SendAsync(sink, Subscription())).ShouldBe(new SubscriptionTestResponse(false, "timeout", 7000));
    }

    [Fact]
    public async Task A_sink_that_throws_gives_a_code_and_none_of_its_text()
    {
        var sink = new SpySink((_, _) => throw new InvalidOperationException("do-not-show-1f6b"));

        (await SendAsync(sink, Subscription())).ShouldBe(new SubscriptionTestResponse(false, "sink_error", 0));
    }

    [Fact]
    public async Task A_sink_that_gives_up_by_itself_is_a_sink_error_and_not_a_timeout()
    {
        var sink = new SpySink((_, _) => throw new OperationCanceledException());

        (await SendAsync(sink, Subscription())).ShouldBe(new SubscriptionTestResponse(false, "sink_error", 0));
    }

    [Fact]
    public async Task A_kind_this_host_does_not_serve_gives_no_sink()
    {
        var sink = new SpySink((_, _) => Task.FromResult(DeliveryAttemptResult.Success));

        (await SendAsync(sink, Subscription() with { Destination = new SubscriptionDestination("kafka", default) }))
            .ShouldBe(new SubscriptionTestResponse(false, "no_sink", 0));

        sink.Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task When_the_caller_goes_away_the_attempt_stops_and_reports_nothing()
    {
        using var caller = new CancellationTokenSource();
        var sink = new SpySink(async (_, token) =>
        {
            await caller.CancelAsync();
            token.ThrowIfCancellationRequested();
            return DeliveryAttemptResult.Success;
        });

        await Should.ThrowAsync<OperationCanceledException>(() => Endpoint(sink, Subscription()).SendAsync(Guid.Empty, caller.Token));
    }

    private static Subscription Subscription() => new(
        Guid.CreateVersion7(),
        "github",
        ["push"],
        new Dictionary<string, string>(),
        new SubscriptionDestination("spy", JsonSerializer.SerializeToElement(new { })),
        ["config:orders-2027"],
        10,
        TimeSpan.FromHours(24),
        Paused: false,
        IngestFixture.Now,
        IngestFixture.Now);

    private SubscriptionTestEndpoint Endpoint(SpySink sink, Subscription subscription) => new(
        new OneSubscription(subscription), new DestinationSinkCatalog([sink]), Options.Create(new DispatcherOptions { AttemptTimeout = AttemptTimeout }), _clock);

    private async Task<SubscriptionTestResponse> SendAsync(SpySink sink, Subscription subscription)
    {
        var result = await Endpoint(sink, subscription).SendAsync(subscription.Id, Ct);
        return ((IValueHttpResult)result).Value.ShouldBeOfType<SubscriptionTestResponse>();
    }

    private sealed class SpySink(Func<DestinationMessage, CancellationToken, Task<DeliveryAttemptResult>> send) : IDestinationSink
    {
        public List<DestinationMessage> Messages { get; } = [];

        public string Kind => "spy";

        public Task<DeliveryAttemptResult> SendAsync(DestinationMessage message, CancellationToken cancellationToken)
        {
            Messages.Add(message);
            return send(message, cancellationToken);
        }
    }

    /// <summary>It can be read and nothing else, so a test send that writes fails its test.</summary>
    private sealed class OneSubscription(Subscription subscription) : ISubscriptionStore
    {
        public Task<Subscription?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult<Subscription?>(subscription);

        public Task<IReadOnlyList<Subscription>> ListAsync(string source, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<Subscription>> ListAllAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task CreateAsync(Subscription subscription, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> UpdateAsync(Subscription subscription, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}

/// <summary>A test send in the real host: a token in, a signed request out to a real HTTPS server, and an unchanged database.</summary>
[Trait("Category", "Integration")]
[Collection(HostTests.Name)]
public sealed class SubscriptionTestHostTests(IngestFixture fixture) : IClassFixture<IngestFixture>, IAsyncLifetime
{
    private const string Hidden = "do-not-show-9e4d";

    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

    private readonly TestIssuer _issuer = new(DateTimeOffset.UtcNow);

    private readonly CapturingLoggerProvider _logs = new();

    private HttpsServer _server = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _server = await HttpsServer.StartAsync(Ct);

    public async ValueTask DisposeAsync()
    {
        _issuer.Dispose();
        await _server.DisposeAsync();
    }

    [Fact]
    public async Task A_paused_subscriptions_server_gets_one_request_that_HookRs_own_verifier_accepts()
    {
        var subscription = await CreateAsync(paused: true);
        var before = await DatabaseAsync();

        var answer = await SendTestAsync(subscription, listed: true, HttpStatusCode.OK);

        answer.ShouldMatch("""^\{"delivered":true,"errorCode":null,"durationMilliseconds":\d+\}$""");
        var request = _server.Requests.ShouldHaveSingleItem();
        request.PathAndQuery.ShouldBe("/" + Hidden);
        new StandardWebhooksVerifier(TimeProvider.System, new StandardWebhooksVerifierOptions())
            .Verify(new WebhookRequest(request.Body, request.Headers, null), [new SigningSecret(_key, null)]).IsValid.ShouldBeTrue();
        using var envelope = JsonDocument.Parse(request.Body);
        envelope.RootElement.GetProperty("type").GetString().ShouldBe("hookr.test");
        (await DatabaseAsync()).ShouldBe(before);
    }

    [Fact]
    public async Task A_server_that_answers_503_gives_the_code_and_leaves_no_row_and_no_circuit_behind()
    {
        _server.Respond = context =>
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return context.Response.WriteAsync("the server's own " + Hidden, Ct);
        };
        var subscription = await CreateAsync();
        var before = await DatabaseAsync();

        (await SendTestAsync(subscription, listed: true, HttpStatusCode.OK)).ShouldStartWith("""{"delivered":false,"errorCode":"http_503",""");

        _server.Requests.Count.ShouldBe(1, "it is never tried again");
        (await DatabaseAsync()).ShouldBe(before);
    }

    [Fact]
    public async Task A_blocked_address_gives_the_code_and_gets_nothing()
    {
        var subscription = await CreateAsync();

        (await SendTestAsync(subscription, listed: false, HttpStatusCode.OK)).ShouldStartWith("""{"delivered":false,"errorCode":"blocked_address",""");

        _server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_deleted_or_unknown_subscription_gets_404_and_nothing_is_sent()
    {
        var deleted = await CreateAsync();
        (await fixture.Subscriptions.DeleteAsync(deleted, Ct)).ShouldBeTrue();

        await SendTestAsync(deleted, listed: true, HttpStatusCode.NotFound);
        await SendTestAsync(Guid.CreateVersion7(), listed: true, HttpStatusCode.NotFound);

        _server.Requests.ShouldBeEmpty();
    }

    private async Task<Guid> CreateAsync(bool paused = false)
    {
        var now = DateTimeOffset.UtcNow;
        var subscription = new Subscription(
            Guid.CreateVersion7(),
            "github",
            ["push"],
            new Dictionary<string, string>(),
            new SubscriptionDestination("http", JsonSerializer.SerializeToElement(new { url = _server.Url("/" + Hidden) })),
            ["config:orders-2027"],
            10,
            TimeSpan.FromHours(24),
            paused,
            now,
            now);
        await fixture.Subscriptions.CreateAsync(subscription, Ct);
        return subscription.Id;
    }

    private async Task<string> SendTestAsync(Guid subscription, bool listed, HttpStatusCode expected)
    {
        var secret = "whsec_" + Convert.ToBase64String(_key);
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:HookR"] = fixture.Database.ConnectionString,
            ["HookR:Admin:Issuer"] = TestIssuer.Issuer,
            ["HookR:Admin:Audience"] = TestIssuer.Audience,
            ["HookR:OutboundSecrets:orders-2027"] = secret,
        };
        if (listed)
        {
            settings["HookR:Http:AllowedDestinations:0"] = string.Create(CultureInfo.InvariantCulture, $"localhost:{_server.Port}");
        }

        await using var host = fixture.Create(settings, services =>
        {
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<ServerTrust>(_server.Trust());
            services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(_logs);
            services.Configure<JwtBearerOptions>(HookRAdminExtensions.BearerScheme, options => options.BackchannelHttpHandler = _issuer);
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _issuer.Token(c => c["scope"] = "subscriptions:write"));
        using var response = await client.PostAsync($"/api/v1/subscriptions/{subscription}/test", content: null, Ct);
        response.StatusCode.ShouldBe(expected);
        var answer = await response.Content.ReadAsStringAsync(Ct);
        foreach (var hidden in new[] { Hidden, secret["whsec_".Length..] })
        {
            answer.ShouldNotContain(hidden);
            _logs.Entries.ShouldNotContain(entry => entry.Text.Contains(hidden, StringComparison.Ordinal));
        }

        return answer;
    }

    /// <summary>How many events, deliveries, and destination records the database holds, and when a subscription last changed.</summary>
    private async Task<string> DatabaseAsync()
    {
        await using var connection = new NpgsqlConnection(fixture.Database.MigratorConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            """
            SELECT concat_ws(' ', (SELECT count(*) FROM inbox_events), (SELECT count(*) FROM outbox_deliveries),
                (SELECT count(*) FROM destination_health), (SELECT max(updated_at) FROM subscriptions))
            """,
            connection);
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }
}
