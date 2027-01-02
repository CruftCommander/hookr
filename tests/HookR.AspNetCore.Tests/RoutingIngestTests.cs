using System.Net;
using System.Text;
using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Routing;
using HookR.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>
/// Ingest queues one delivery for each matching subscription (ADR 0008, decision 3; card P-06). That the event and its
/// deliveries commit together or not at all is the inbox store's contract, tested with the stores.
/// </summary>
[Trait("Category", "Integration")]
[Collection(HostTests.Name)]
public sealed class RoutingIngestTests(IngestFixture fixture) : IClassFixture<IngestFixture>
{
    [Fact]
    public async Task Each_matching_subscription_gets_one_pending_row_and_no_other_does()
    {
        var eventType = NewEventType();
        var exact = await CreateAsync(New(eventType + ".opened"));
        var paused = await CreateAsync(New(eventType + ".*") with { Paused = true });
        await CreateAsync(New(eventType));
        await CreateAsync(New(eventType + ".closed"));
        await CreateAsync(New(eventType + ".*") with { Source = "stripe" });
        await CreateAsync(New(eventType + ".*") with { AttributeFilter = new Dictionary<string, string> { ["datacontenttype"] = "text/plain" } });
        var filtered = await CreateAsync(New(eventType + ".*") with { AttributeFilter = new Dictionary<string, string> { ["datacontenttype"] = "application/json" } });
        var deleted = await CreateAsync(New(eventType + ".*"));
        (await fixture.Subscriptions.DeleteAsync(deleted, Ct)).ShouldBeTrue();

        using var response = await PostGitHubAsync(eventType);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var rows = await DeliveriesAsync(eventType);
        rows.Select(r => r.SubscriptionId).ShouldBe([exact, paused, filtered], ignoreOrder: true);
        rows.ShouldAllBe(r => r.State == nameof(DeliveryState.Pending));
    }

    [Fact]
    public async Task An_event_no_subscription_wants_is_stored_with_no_rows()
    {
        var eventType = NewEventType();

        using var response = await PostGitHubAsync(eventType);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await CountEventsAsync(eventType)).ShouldBe(1);
        (await DeliveriesAsync(eventType)).ShouldBeEmpty();
    }

    [Fact]
    public async Task When_the_subscriptions_cannot_be_read_nothing_is_stored_and_the_sender_gets_a_500()
    {
        var eventType = NewEventType();
        var reader = new SpyReader(fail: true);
        await using var host = HostWith(reader);

        using var response = await PostGitHubAsync(eventType, host.CreateClient());

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldNotContain(SpyReader.Detail);
        reader.Sources.ShouldBe(["github"]);
        (await CountEventsAsync(eventType)).ShouldBe(0);
    }

    [Fact]
    public async Task A_body_refused_for_a_card_number_never_reaches_the_subscription_read()
    {
        var reader = new SpyReader(fail: false);
        await using var host = HostWith(reader);

        using var refused = await PostGitHubAsync(NewEventType(), host.CreateClient(), note: "card 4242 4242 4242 4242");
        refused.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        reader.Sources.ShouldBeEmpty();

        // The same request without the number does reach it, so the spy is really in the path.
        using var accepted = await PostGitHubAsync(NewEventType(), host.CreateClient());
        accepted.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        reader.Sources.ShouldBe(["github"]);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Each test uses its own event type, so the subscriptions of one never match another's event.
    private static string NewEventType() => "t_" + UniqueToken.New();

    private static Subscription New(string pattern) => new(
        Guid.CreateVersion7(),
        "github",
        [pattern],
        new Dictionary<string, string>(),
        new SubscriptionDestination("http", JsonSerializer.SerializeToElement(new { url = "https://example.com/hooks" })),
        SigningSecretRefs: [],
        MaxAttempts: 10,
        MaxAge: TimeSpan.FromHours(24),
        Paused: false,
        CreatedAt: IngestFixture.Now,
        UpdatedAt: IngestFixture.Now);

    private async Task<Guid> CreateAsync(Subscription subscription)
    {
        await fixture.Subscriptions.CreateAsync(subscription, Ct);
        return subscription.Id;
    }

    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> HostWith(ISubscriptionReader reader) => fixture.Create(
        new Dictionary<string, string?>
        {
            ["ConnectionStrings:HookR"] = fixture.Database.ConnectionString,
            ["HookR:Sources:github:Scheme"] = "github",
            ["HookR:Sources:github:Secrets:0:Value"] = fixture.GitHub.Secret,
        },
        services => services.AddSingleton(reader));

    private async Task<HttpResponseMessage> PostGitHubAsync(string eventType, HttpClient? client = null, string note = "none")
    {
        var body = $$"""{"action":"opened","note":"{{note}}","n":"{{UniqueToken.New()}}"}""";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/github") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Hub-Signature-256", Signing.GitHub(fixture.GitHub.Secret, body));
        request.Headers.Add("X-GitHub-Delivery", Guid.NewGuid().ToString());
        request.Headers.Add("X-GitHub-Event", eventType);
        return await (client ?? fixture.Factory.CreateClient()).SendAsync(request, Ct);
    }

    private async Task<long> CountEventsAsync(string eventType)
    {
        await using var connection = new NpgsqlConnection(fixture.Database.MigratorConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM inbox_events WHERE ce_type = @type", connection);
        command.Parameters.AddWithValue("type", $"github.{eventType}.opened");
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private async Task<IReadOnlyList<(Guid SubscriptionId, string State)>> DeliveriesAsync(string eventType)
    {
        await using var connection = new NpgsqlConnection(fixture.Database.MigratorConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            """
            SELECT o.subscription_id, o.state
            FROM outbox_deliveries o JOIN inbox_events e ON e.id = o.inbox_event_id
            WHERE e.ce_type = @type
            """,
            connection);
        command.Parameters.AddWithValue("type", $"github.{eventType}.opened");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<(Guid, string)>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add((reader.GetGuid(0), reader.GetString(1)));
        }

        return rows;
    }

    /// <summary>Records each read, then fails or finds nothing.</summary>
    private sealed class SpyReader(bool fail) : ISubscriptionReader
    {
        public const string Detail = "subscription read failed in a test";

        public List<string> Sources { get; } = [];

        public Task<IReadOnlyList<Subscription>> ListAsync(string source, CancellationToken cancellationToken)
        {
            Sources.Add(source);
            return fail ? throw new InvalidOperationException(Detail) : Task.FromResult<IReadOnlyList<Subscription>>([]);
        }
    }
}
