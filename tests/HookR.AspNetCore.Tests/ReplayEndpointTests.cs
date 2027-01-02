using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Routing;
using HookR.Core.Storage;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>The filtered replay's handler (card P-19), with a stand-in store.</summary>
public sealed class ReplayEndpointTests
{
    private const string Range = "\"receivedFrom\": \"2027-01-01T00:00:00Z\", \"receivedTo\": \"2027-01-02T00:00:00Z\"";

    private static readonly DateTimeOffset Now = new(2027, 1, 2, 15, 0, 0, TimeSpan.Zero);

    private static readonly ReplayFilter OneDay = new(new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2027, 1, 2, 0, 0, 0, TimeSpan.Zero));

    private readonly FakeStore _store = new();

    [Fact]
    public async Task A_dry_run_answers_with_the_count_and_only_counts()
    {
        _store.Result = new FilteredReplayResult(FilteredReplayStatus.Counted, 12_345);

        var answer = await SendAsync($$"""{"dryRun": true, {{Range}}}""");

        answer.ShouldBeOfType<Ok<FilteredReplayResponse>>().Value.ShouldBe(new FilteredReplayResponse(true, 12_345, null));
        _store.Calls.ShouldBe([$"count {OneDay}"]);
    }

    [Fact]
    public async Task A_replay_passes_every_field_and_the_limit_and_answers_202_with_its_id()
    {
        var subscription = Guid.CreateVersion7();
        _store.Result = new FilteredReplayResult(FilteredReplayStatus.Replayed, 3);

        var answer = await SendAsync(
            $$"""{"dryRun": false, {{Range}}, "subscriptionId": "{{subscription}}", "source": "github", "type": "github.push"}""");

        var response = answer.ShouldBeOfType<Accepted<FilteredReplayResponse>>().Value.ShouldNotBeNull();
        (response.DryRun, response.Count).ShouldBe((false, 3));
        response.ReplayId!.Value.ToString()[..13].ShouldBe(Guid.CreateVersion7(Now).ToString()[..13], "the id's time comes from the TimeProvider");
        _store.Calls.ShouldBe([$"replay {OneDay with { SubscriptionId = subscription, Source = "github", Type = "github.push" }} {response.ReplayId} 10000"]);
    }

    [Fact]
    public async Task Too_many_matches_answer_422_with_the_count_and_the_limit()
    {
        _store.Result = new FilteredReplayResult(FilteredReplayStatus.TooMany, 10_001);

        var problem = (await SendAsync($$"""{"dryRun": false, {{Range}}}""")).ShouldBeOfType<ProblemHttpResult>();

        problem.StatusCode.ShouldBe(StatusCodes.Status422UnprocessableEntity);
        problem.ProblemDetails.Extensions["count"].ShouldBe(10_001);
        problem.ProblemDetails.Extensions["limit"].ShouldBe(10_000);
    }

    [Fact]
    public async Task An_unknown_subscription_answers_404()
    {
        _store.Result = new FilteredReplayResult(FilteredReplayStatus.SubscriptionNotFound, 0);

        (await SendAsync($$"""{"dryRun": true, {{Range}}}""")).ShouldBeOfType<ProblemHttpResult>().StatusCode.ShouldBe(StatusCodes.Status404NotFound);
    }

    [Theory]
    [InlineData("null", "dryRun receivedFrom receivedTo")]
    [InlineData("{}", "dryRun receivedFrom receivedTo")]
    [InlineData("{" + Range + "}", "dryRun")]
    [InlineData("""{"dryRun": null, "receivedFrom": "2027-01-01T00:00:00Z"}""", "dryRun receivedTo")]
    [InlineData("""{"dryRun": true, "receivedTo": "2027-01-01T00:00:00Z"}""", "receivedFrom")]
    [InlineData("""{"dryRun": true, "receivedFrom": "2027-01-01T00:00:00Z", "receivedTo": "2027-01-01T00:00:00Z"}""", "receivedTo")]
    [InlineData("""{"dryRun": true, "receivedFrom": "do-not-show"}""", "receivedFrom")]
    [InlineData("{\"dryRun\": \"do-not-show\", " + Range + "}", "dryRun")]
    [InlineData("{\"dryRun\": false, " + Range + ", \"subscription\": \"do-not-show\"}", "subscription")]
    [InlineData("[]", "")]
    public async Task A_bad_body_answers_400_names_each_field_and_never_reaches_the_store(string body, string fields)
    {
        var problem = (await SendAsync(body)).ShouldBeOfType<ProblemHttpResult>();

        problem.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
        var errors = problem.ProblemDetails.ShouldBeOfType<HttpValidationProblemDetails>().Errors;
        string.Join(' ', errors.Keys).ShouldBe(fields);
        errors.Values.SelectMany(messages => messages).ShouldNotContain(message => message.Contains("do-not-show", StringComparison.Ordinal));
        _store.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("source", 100)]
    [InlineData("type", 200)]
    public async Task A_source_or_type_longer_than_its_column_answers_400(string field, int longest)
    {
        _store.Result = new FilteredReplayResult(FilteredReplayStatus.Counted, 0);

        (await SendAsync($$"""{"dryRun": true, {{Range}}, "{{field}}": "{{new string('x', longest)}}"}""")).ShouldBeOfType<Ok<FilteredReplayResponse>>();
        var problem = (await SendAsync($$"""{"dryRun": true, {{Range}}, "{{field}}": "{{new string('x', longest + 1)}}"}""")).ShouldBeOfType<ProblemHttpResult>();

        problem.ProblemDetails.ShouldBeOfType<HttpValidationProblemDetails>().Errors.Keys.ShouldBe([field]);
        _store.Calls.Count.ShouldBe(1);
    }

    private Task<IResult> SendAsync(string body) =>
        new ReplayEndpoints(_store, new FakeTimeProvider(Now)).ReplayAsync(JsonSerializer.Deserialize<JsonElement>(body), TestContext.Current.CancellationToken);

    private sealed class FakeStore : IFilteredReplayStore
    {
        public FilteredReplayResult Result { get; set; } = null!;

        public List<string> Calls { get; } = [];

        public Task<FilteredReplayResult> CountAsync(ReplayFilter filter, CancellationToken cancellationToken)
        {
            Calls.Add($"count {filter}");
            return Task.FromResult(Result);
        }

        public Task<FilteredReplayResult> ReplayAsync(ReplayFilter filter, Guid replayId, int maxDeliveries, CancellationToken cancellationToken)
        {
            Calls.Add(string.Create(CultureInfo.InvariantCulture, $"replay {filter} {replayId} {maxDeliveries}"));
            return Task.FromResult(Result);
        }
    }
}

/// <summary>A new subscriber catches up through the real host (card P-19), on a real PostgreSQL.</summary>
[Trait("Category", "Integration")]
[Collection(HostTests.Name)]
public sealed class ReplayHostTests(IngestFixture fixture) : IClassFixture<IngestFixture>, IDisposable
{
    private readonly TestIssuer _issuer = new(DateTimeOffset.UtcNow);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _issuer.Dispose();

    [Fact]
    public async Task A_handler_subscribed_after_an_event_gets_it_through_a_replay()
    {
        var received = new TaskCompletionSource<DestinationMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = fixture.Create(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:HookR"] = fixture.Database.ConnectionString,
                ["HookR:Admin:Issuer"] = TestIssuer.Issuer,
                ["HookR:Admin:Audience"] = TestIssuer.Audience,
                ["HookR:Sources:github:Scheme"] = "github",
                ["HookR:Sources:github:Secrets:0:Value"] = fixture.GitHub.Secret,
                ["HookR:Dispatcher:PollInterval"] = "00:00:00.020",
            },
            services =>
            {
                services.AddSingleton(TimeProvider.System);
                services.AddSingleton(received);
                services.AddHookRHandler<FirstHandler>("first");
                services.Configure<JwtBearerOptions>(HookRAdminExtensions.BearerScheme, options => options.BackchannelHttpHandler = _issuer);
            },
            runDispatcher: true);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _issuer.Token(c => c["scope"] = "events:replay"));
        var type = "t_" + UniqueToken.New();
        await PostWebhookAsync(client, type);
        var now = DateTimeOffset.UtcNow;
        var subscription = new Subscription(
            Guid.CreateVersion7(), "github", [type], new Dictionary<string, string>(),
            new SubscriptionDestination("handler", JsonSerializer.Deserialize<JsonElement>("""{"name": "first"}""")),
            [], 10, TimeSpan.FromHours(1), Paused: false, now, now);
        await fixture.Subscriptions.CreateAsync(subscription, Ct);

        var dryRun = await ReplayAsync(client, subscription.Id, now, dryRun: true);
        dryRun.GetProperty("count").GetInt32().ShouldBe(1);
        received.Task.IsCompleted.ShouldBeFalse();
        (await ReplayAsync(client, subscription.Id, now, dryRun: false)).GetProperty("count").GetInt32().ShouldBe(1);

        (await received.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Envelope.Type.ShouldBe("github." + type);
    }

    private static async Task<JsonElement> ReplayAsync(HttpClient client, Guid subscription, DateTimeOffset now, bool dryRun)
    {
        var body = JsonSerializer.Serialize(new { dryRun, subscriptionId = subscription, receivedFrom = now.AddHours(-1), receivedTo = now.AddHours(1) });
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/api/v1/replays", content, Ct);
        response.StatusCode.ShouldBe(dryRun ? HttpStatusCode.OK : HttpStatusCode.Accepted);
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync(Ct));
    }

    private async Task PostWebhookAsync(HttpClient client, string type)
    {
        var body = $$"""{"n":"{{UniqueToken.New()}}"}""";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/github") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Hub-Signature-256", Signing.GitHub(fixture.GitHub.Secret, body));
        request.Headers.Add("X-GitHub-Delivery", Guid.NewGuid().ToString());
        request.Headers.Add("X-GitHub-Event", type);
        using var response = await client.SendAsync(request, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    private sealed class FirstHandler(TaskCompletionSource<DestinationMessage> received) : IWebhookHandler
    {
        public Task HandleAsync(DestinationMessage message, CancellationToken cancellationToken)
        {
            received.TrySetResult(message);
            return Task.CompletedTask;
        }
    }
}
