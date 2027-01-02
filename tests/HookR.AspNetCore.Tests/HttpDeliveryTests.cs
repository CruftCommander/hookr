using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Routing;
using HookR.Core.Storage;
using HookR.Sinks.Http;
using HookR.Sinks.Http.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>
/// The whole path over HTTP in the real host (card P-12): a signed webhook in, a signed request out to a real HTTPS
/// server, the outbox row finished. The server is on loopback, so the address check is part of every run.
/// </summary>
[Trait("Category", "Integration")]
[Collection(HostTests.Name)]
public sealed class HttpDeliveryTests(IngestFixture fixture) : IClassFixture<IngestFixture>
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_stored_event_reaches_a_listed_destination_signed_and_ends_delivered()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        await using var server = await HttpsServer.StartAsync(Ct);

        var (row, body) = await DeliverAsync(server, key, listed: true);

        row.ShouldBe(row with { State = nameof(DeliveryState.Delivered), Attempts = 1, ErrorCode = null });
        var request = server.Requests.ShouldHaveSingleItem();
        request.PathAndQuery.ShouldBe("/inbox");
        request.Headers["webhook-id"].ShouldBe(row.EventId.ToString());
        byte[] signed = [.. Encoding.UTF8.GetBytes($"{request.Headers["webhook-id"]}.{request.Headers["webhook-timestamp"]}."), .. request.Body];
        request.Headers["webhook-signature"].ShouldBe("v1," + Convert.ToBase64String(HMACSHA256.HashData(key, signed)));
        using var envelope = JsonDocument.Parse(request.Body);
        envelope.RootElement.GetProperty("id").GetString().ShouldBe(row.EventId.ToString());
        envelope.RootElement.GetProperty("data").GetProperty("n").GetString().ShouldBe(body);
    }

    [Fact]
    public async Task The_same_destination_gets_nothing_when_the_deployment_does_not_list_it()
    {
        await using var server = await HttpsServer.StartAsync(Ct);

        var (row, _) = await DeliverAsync(server, RandomNumberGenerator.GetBytes(32), listed: false);

        row.ShouldBe(row with { State = nameof(DeliveryState.DeadLettered), Attempts = 2, ErrorCode = "blocked_address" });
        server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_host_does_not_start_when_its_own_database_is_listed()
    {
        var database = new NpgsqlConnectionStringBuilder(fixture.Database.ConnectionString);
        (await StartupProblemAsync(new Dictionary<string, string?>
        {
            ["ConnectionStrings:HookR"] = fixture.Database.ConnectionString,
            ["HookR:Http:AllowedDestinations:0"] = string.Create(CultureInfo.InvariantCulture, $"{database.Host}:{database.Port}"),
        })).ShouldContain("is HookR's own database");
    }

    [Theory]
    [InlineData("/var/run/postgresql")]
    [InlineData("@hookr")]
    public async Task The_host_refuses_a_list_when_its_database_is_a_local_socket(string socket) =>
        (await StartupProblemAsync(new Dictionary<string, string?>
        {
            ["ConnectionStrings:HookR"] = new NpgsqlConnectionStringBuilder(fixture.Database.ConnectionString) { Host = socket }.ConnectionString,
            ["HookR:Http:AllowedDestinations:0"] = "orders.internal:8443",
        })).ShouldContain("did not say where its database is");

    /// <summary>
    /// What the real host's startup check says about these settings. The check runs where the host runs it, and its error is
    /// kept here instead of stopping the host, because a host that fails to start can race its own disposal and hide the
    /// error (see <see cref="StartupTests"/>).
    /// </summary>
    private async Task<string> StartupProblemAsync(Dictionary<string, string?> settings)
    {
        OptionsValidationException? problem = null;
        await using var host = fixture.Create(settings, services =>
        {
            var check = services.Single(service => service.ServiceType == typeof(IStartupValidator)).ImplementationType!;
            services.AddSingleton<IStartupValidator>(provider => new KeptProblem(
                (IStartupValidator)ActivatorUtilities.CreateInstance(provider, check), error => problem = error));
        });
        _ = host.Server;
        return problem.ShouldNotBeNull("the startup check found nothing wrong").Message;
    }

    private async Task<(DeliveryRow Row, string Body)> DeliverAsync(HttpsServer server, byte[] key, bool listed)
    {
        var eventType = "t_" + UniqueToken.New();
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:HookR"] = fixture.Database.ConnectionString,
            ["HookR:Sources:github:Scheme"] = "github",
            ["HookR:Sources:github:Secrets:0:Value"] = fixture.GitHub.Secret,
            ["HookR:Dispatcher:PollInterval"] = "00:00:00.020",
            ["HookR:Dispatcher:Retry:BaseDelay"] = "00:00:00.010",
            ["HookR:OutboundSecrets:orders-2027"] = "whsec_" + Convert.ToBase64String(key),
        };
        if (listed)
        {
            settings["HookR:Http:AllowedDestinations:0"] = string.Create(CultureInfo.InvariantCulture, $"localhost:{server.Port}");
        }

        await using var host = fixture.Create(
            settings,
            services =>
            {
                services.AddSingleton(TimeProvider.System);
                services.AddSingleton<ServerTrust>(server.Trust());
            },
            runDispatcher: true);
        var now = DateTimeOffset.UtcNow;
        await fixture.Subscriptions.CreateAsync(
            new Subscription(
                Guid.CreateVersion7(),
                "github",
                [eventType],
                new Dictionary<string, string>(),
                new SubscriptionDestination("http", JsonSerializer.SerializeToElement(new { url = server.Url("/inbox") })),
                ["config:orders-2027"],
                MaxAttempts: 2,
                TimeSpan.FromHours(24),
                Paused: false,
                now,
                now),
            Ct);

        var token = UniqueToken.New();
        var body = $$"""{"n":"{{token}}"}""";
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/github") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Hub-Signature-256", Signing.GitHub(fixture.GitHub.Secret, body));
        request.Headers.Add("X-GitHub-Delivery", Guid.NewGuid().ToString());
        request.Headers.Add("X-GitHub-Event", eventType);
        using var response = await client.SendAsync(request, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        return (await FinishedRowAsync(eventType), token);
    }

    private async Task<DeliveryRow> FinishedRowAsync(string eventType)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(Patience);
        await using var connection = new NpgsqlConnection(fixture.Database.MigratorConnectionString);
        await connection.OpenAsync(timeout.Token);
        while (true)
        {
            await using (var command = new NpgsqlCommand(
                """
                SELECT e.id, o.state, o.attempt_count, o.last_error_code
                FROM outbox_deliveries o JOIN inbox_events e ON e.id = o.inbox_event_id
                WHERE e.ce_type = @type AND o.state IN ('Delivered', 'DeadLettered')
                """,
                connection))
            {
                command.Parameters.AddWithValue("type", "github." + eventType);
                await using var reader = await command.ExecuteReaderAsync(timeout.Token);
                if (await reader.ReadAsync(timeout.Token))
                {
                    return new DeliveryRow(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetValue(3) as string);
                }
            }

            await Task.Delay(20, timeout.Token);
        }
    }

    private sealed record DeliveryRow(Guid EventId, string State, int Attempts, string? ErrorCode);

    private sealed class KeptProblem(IStartupValidator inner, Action<OptionsValidationException> keep) : IStartupValidator
    {
        public void Validate()
        {
            try
            {
                inner.Validate();
            }
            catch (OptionsValidationException error)
            {
                keep(error);
            }
        }
    }
}
