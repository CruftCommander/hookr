using System.Net;
using System.Net.Http.Json;
using System.Text;
using HookR.Core.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>
/// The admin recovery routes (card M4-06) on a minimal test server with a fake store. The placeholder policy denies
/// everyone; tests that exercise the handlers replace it, which only a test host does.
/// </summary>
public sealed class AdminEndpointTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 23, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/api/v1/events/0193c1d2-0000-7000-8000-000000000001/replay", null)]
    [InlineData("/api/v1/dead-letters/requeue", """{"dryRun":true}""")]
    public async Task Without_a_test_policy_every_admin_route_returns_401_and_never_reaches_the_store(string path, string? body)
    {
        var store = new FakeRecoveryStore();
        await using var app = await StartAsync(store, allowAll: false);

        using var response = await app.GetTestClient().PostAsync(path, Json(body), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        store.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Replay_returns_202_with_the_replay_id_and_count()
    {
        var eventId = Guid.CreateVersion7();
        var store = new FakeRecoveryStore { Replay = new ReplayResult(ReplayStatus.Replayed, 2) };
        await using var app = await StartAsync(store);

        using var response = await app.GetTestClient().PostAsync($"/api/v1/events/{eventId}/replay", null, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var body = (await response.Content.ReadFromJsonAsync<ReplayResponse>(Ct)).ShouldNotBeNull();
        body.DeliveryCount.ShouldBe(2);
        body.ReplayId.Version.ShouldBe(7);
        store.Calls.ShouldBe([$"replay {eventId} {body.ReplayId}"]);
        Guid.CreateVersion7(Now).ToString()[..13].ShouldBe(body.ReplayId.ToString()[..13], "the replay id's time comes from the TimeProvider");
    }

    [Theory]
    [InlineData(ReplayStatus.NotFound, HttpStatusCode.NotFound)]
    [InlineData(ReplayStatus.NothingToReplay, HttpStatusCode.Conflict)]
    public async Task Replay_maps_a_refusal_to_a_problem(ReplayStatus status, HttpStatusCode expected)
    {
        await using var app = await StartAsync(new FakeRecoveryStore { Replay = new ReplayResult(status, 0) });

        using var response = await app.GetTestClient().PostAsync($"/api/v1/events/{Guid.CreateVersion7()}/replay", null, Ct);

        response.StatusCode.ShouldBe(expected);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("""{"source":"github"}""")]
    [InlineData("""{"dryRun":null}""")]
    public async Task Requeue_without_dryRun_returns_400_and_changes_nothing(string? body)
    {
        var store = new FakeRecoveryStore();
        await using var app = await StartAsync(store);

        using var response = await app.GetTestClient().PostAsync("/api/v1/dead-letters/requeue", Json(body), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        store.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"dryRun":"yes"}""")]
    [InlineData("""{"dryRun":true,"receivedFrom":"2026-12-15T00:00:00Z","receivedTo":"2026-12-15T00:00:00Z"}""")]
    [InlineData("""{"dryRun":true,"receivedFrom":"2026-12-16T00:00:00Z","receivedTo":"2026-12-15T00:00:00Z"}""")]
    public async Task Requeue_with_an_invalid_body_returns_400(string body)
    {
        var store = new FakeRecoveryStore();
        await using var app = await StartAsync(store);

        using var response = await app.GetTestClient().PostAsync("/api/v1/dead-letters/requeue", Json(body), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        store.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Requeue_rejects_a_source_or_type_longer_than_its_column()
    {
        var store = new FakeRecoveryStore();
        await using var app = await StartAsync(store);
        var client = app.GetTestClient();

        using var source = await client.PostAsJsonAsync("/api/v1/dead-letters/requeue", new { dryRun = true, source = new string('s', 101) }, Ct);
        using var type = await client.PostAsJsonAsync("/api/v1/dead-letters/requeue", new { dryRun = true, type = new string('t', 201) }, Ct);
        using var longest = await client.PostAsJsonAsync(
            "/api/v1/dead-letters/requeue", new { dryRun = true, source = new string('s', 100), type = new string('t', 200) }, Ct);

        source.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await source.Content.ReadAsStringAsync(Ct)).ShouldContain("source");
        type.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await type.Content.ReadAsStringAsync(Ct)).ShouldContain("type");
        longest.StatusCode.ShouldBe(HttpStatusCode.OK);
        store.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Requeue_dry_run_returns_the_count_and_calls_only_the_count()
    {
        var store = new FakeRecoveryStore { DeadLetters = 4 };
        await using var app = await StartAsync(store);

        using var response = await app.GetTestClient().PostAsync("/api/v1/dead-letters/requeue", Json("""{"dryRun":true}"""), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<RequeueResponse>(Ct)).ShouldBe(new RequeueResponse(true, 4));
        store.Calls.ShouldBe([$"count {new DeadLetterFilter()}"]);
    }

    [Fact]
    public async Task Requeue_without_dry_run_requeues_with_the_filter_and_returns_how_many_moved()
    {
        var store = new FakeRecoveryStore { DeadLetters = 3 };
        await using var app = await StartAsync(store);
        var subscription = Guid.CreateVersion7();
        var from = new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

        using var response = await app.GetTestClient().PostAsJsonAsync(
            "/api/v1/dead-letters/requeue",
            new { dryRun = false, subscriptionId = subscription, source = "github", type = "github.push", receivedFrom = from, receivedTo = from.AddDays(1) },
            Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<RequeueResponse>(Ct)).ShouldBe(new RequeueResponse(false, 3));
        store.Calls.ShouldBe([$"requeue {new DeadLetterFilter(subscription, "github", "github.push", from, from.AddDays(1))}"]);
    }

    private static StringContent? Json(string? body) =>
        body is null ? null : new StringContent(body, Encoding.UTF8, "application/json");

    private static async Task<WebApplication> StartAsync(FakeRecoveryStore store, bool allowAll = true)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        builder.Services.AddSingleton<IDeliveryRecoveryStore>(store);
        builder.Services.AddHookRAdmin();
        if (allowAll)
        {
            // What a test host does, and only a test host: replace the placeholder deny-all policy.
            builder.Services.Configure<AuthorizationOptions>(options =>
                options.AddPolicy(HookRAdminExtensions.AdminPolicy, policy => policy.RequireAssertion(_ => true)));
        }

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapHookRAdmin();
        await app.StartAsync(Ct);
        return app;
    }

    private sealed class FakeRecoveryStore : IDeliveryRecoveryStore
    {
        public List<string> Calls { get; } = [];

        public ReplayResult Replay { get; init; } = new(ReplayStatus.Replayed, 1);

        public int DeadLetters { get; init; }

        public Task<ReplayResult> ReplayAsync(Guid eventId, Guid replayId, CancellationToken cancellationToken)
        {
            Calls.Add($"replay {eventId} {replayId}");
            return Task.FromResult(Replay);
        }

        public Task<int> CountDeadLettersAsync(DeadLetterFilter filter, CancellationToken cancellationToken)
        {
            Calls.Add($"count {filter}");
            return Task.FromResult(DeadLetters);
        }

        public Task<int> RequeueAsync(DeadLetterFilter filter, CancellationToken cancellationToken)
        {
            Calls.Add($"requeue {filter}");
            return Task.FromResult(DeadLetters);
        }
    }
}
