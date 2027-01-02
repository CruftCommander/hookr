using System.Text.Json;
using HookR.Core.Storage;
using HookR.Storage.Postgres;
using HookR.Storage.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace HookR.AspNetCore.Tests;

/// <summary>
/// The HookR host on a test server, backed by a real PostgreSQL (roles, migrations, app login) and a fixed clock. One
/// source per built-in scheme, plus a spy source with a tiny body cap. Secrets are generated per run, except GitHub's,
/// which is the published vector so the fixture's signature verifies.
/// </summary>
public sealed class IngestFixture : IAsyncLifetime
{
    public static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    public const int SpyCap = 16;

    public PostgresFixture Database { get; } = new();

    public SpyVerifierProvider Spy { get; } = new();

    public CapturingLoggerProvider Logs { get; } = new();

    public FakeTimeProvider Clock { get; } = new(Now);

    public GitHubFixture GitHub { get; } = GitHubFixture.Load();

    public string SlackSecret { get; } = Signing.NewSecret();

    public string StripeSecret { get; } = "whsec_" + Signing.NewSecret();

    public byte[] StandardKey { get; } = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

    public byte[] SubjectKey { get; } = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

    /// <summary>A subscription store on the host's own registrations, for the tenant the host serves.</summary>
    public ISubscriptionStore Subscriptions => new PostgresSubscriptionStore(
        Factory.Services.GetRequiredService<IDbContextFactory<HookRDbContext>>(),
        Factory.Services.GetRequiredService<ITenantDatabaseResolver>());

    /// <summary>Every event the host handed to the inbox store, so a test can inspect the envelope it built.</summary>
    public CapturingInboxStore Captured { get; private set; } = null!;

    public WebApplicationFactory<Program> Factory { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await Database.InitializeAsync();
        Factory = Create(new Dictionary<string, string?>
        {
            ["ConnectionStrings:HookR"] = Database.ConnectionString,
            ["HookR:Sources:github:Scheme"] = "github",
            ["HookR:Sources:github:Secrets:0:Value"] = GitHub.Secret,
            ["HookR:Sources:slack:Scheme"] = "slack",
            ["HookR:Sources:slack:Secrets:0:Value"] = SlackSecret,
            ["HookR:Sources:shopify:Scheme"] = "shopify",
            ["HookR:Sources:shopify:Secrets:0:Value"] = Signing.NewSecret(),
            ["HookR:Sources:stripe:Scheme"] = "stripe",
            ["HookR:Sources:stripe:Secrets:0:Value"] = StripeSecret,
            ["HookR:Sources:standard:Scheme"] = "standard-webhooks",
            ["HookR:Sources:standard:Secrets:0:Value"] = "whsec_" + Convert.ToBase64String(StandardKey),
            ["HookR:Sources:stripe:SubjectKeyPaths:0"] = "$.data.object.customer_email",
            ["HookR:Sources:stripe:ResourceVersionJsonPath"] = "$.data.object.updated",
            ["HookR:Sources:stripe:CardDetectionExcludedPaths:0"] = "$.data.object.reference",
            ["HookR:SubjectKeys:CurrentVersion"] = "1",
            ["HookR:SubjectKeys:Keys:1"] = Convert.ToBase64String(SubjectKey),
            ["HookR:Sources:generic:Scheme"] = "generic-hmac",
            ["HookR:Sources:generic:Secrets:0:Value"] = Signing.NewSecret(),
            ["HookR:Sources:generic:GenericHmac:SignatureHeader"] = "X-Signature",
            ["HookR:Sources:generic:GenericHmac:ReplayProtection"] = "None",
            ["HookR:Sources:spy:Scheme"] = "spy",
            ["HookR:Sources:spy:Secrets:0:Value"] = Signing.NewSecret(),
            ["HookR:Sources:spy:MaxBodyBytes"] = SpyCap.ToString(System.Globalization.CultureInfo.InvariantCulture),
        },
        services => services.CaptureInboxEvents());
        _ = Factory.Server; // start the host now, so startup failures surface here
        Captured = Factory.Services.GetRequiredService<CapturingInboxStore>();
    }

    /// <summary>
    /// A host on these settings. HookR's background services are left out unless <paramref name="runDispatcher"/> is true,
    /// so no host attempts the deliveries that another test's host wrote to the same database.
    /// </summary>
    public WebApplicationFactory<Program> Create(
        IDictionary<string, string?> settings, Action<IServiceCollection>? configure = null, bool runDispatcher = false) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(settings));
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(Clock);
                services.AddSingleton<VerifierProvider>(Spy);
                services.AddSingleton<ILoggerProvider>(Logs);
                configure?.Invoke(services);
                if (!runDispatcher)
                {
                    // By base class, so a background service added later is left out too.
                    foreach (var service in services.Where(s => s.ServiceType == typeof(IHostedService)
                        && s.ImplementationType is { } type
                        && type.Assembly == typeof(DispatcherService).Assembly
                        && type.IsSubclassOf(typeof(BackgroundService))).ToList())
                    {
                        services.Remove(service);
                    }
                }
            });
        });

    public async ValueTask DisposeAsync()
    {
        if (Factory is not null)
        {
            await Factory.DisposeAsync();
        }

        await Database.DisposeAsync();
    }
}

/// <summary>The published GitHub vector from tests/fixtures/verifiers/github.</summary>
public sealed record GitHubFixture(string Secret, string Body, string Signature)
{
    public static GitHubFixture Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "verifiers", "github", "docs-hello-world.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        return new GitHubFixture(
            root.GetProperty("secret").GetProperty("value").GetString()!,
            root.GetProperty("body").GetProperty("value").GetString()!,
            root.GetProperty("headers").GetProperty("X-Hub-Signature-256").GetString()!);
    }
}
