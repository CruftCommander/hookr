using System.Text.Json;
using HookR.Storage.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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
            ["HookR:Sources:standard:Secrets:0:Value"] = "whsec_" + Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
            ["HookR:Sources:generic:Scheme"] = "generic-hmac",
            ["HookR:Sources:generic:Secrets:0:Value"] = Signing.NewSecret(),
            ["HookR:Sources:generic:GenericHmac:SignatureHeader"] = "X-Signature",
            ["HookR:Sources:generic:GenericHmac:ReplayProtection"] = "None",
            ["HookR:Sources:spy:Scheme"] = "spy",
            ["HookR:Sources:spy:Secrets:0:Value"] = Signing.NewSecret(),
            ["HookR:Sources:spy:MaxBodyBytes"] = SpyCap.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });
        _ = Factory.Server; // start the host now, so startup failures surface here
    }

    public WebApplicationFactory<Program> Create(IDictionary<string, string?> settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(settings));
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(Clock);
                services.AddSingleton<VerifierProvider>(Spy);
                services.AddSingleton<ILoggerProvider>(Logs);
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
