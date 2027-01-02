using System.Security.Cryptography;
using HookR.Core.Delivery;
using HookR.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>Outbound signing secrets by name from configuration (card P-10; ADR 0008, decision 6). Every secret is generated.</summary>
public sealed class OutboundSecretTests
{
    private const string Section = "HookR:OutboundSecrets:";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task One_and_two_references_resolve_in_order()
    {
        var (first, second) = (RandomNumberGenerator.GetBytes(24), RandomNumberGenerator.GetBytes(64));
        using var provider = Build(new() { [Section + "orders-2026"] = Whsec(first), [Section + "orders-2027"] = Whsec(second) });
        provider.GetRequiredService<IStartupValidator>().Validate();
        var secrets = provider.GetRequiredService<IOutboundSecretProvider>();

        (await ResolveAsync(secrets, "config:orders-2027")).ShouldBe([Convert.ToHexString(second)]);
        (await ResolveAsync(secrets, "config:orders-2027", "config:orders-2026")).ShouldBe([Convert.ToHexString(second), Convert.ToHexString(first)]);
        (await ResolveAsync(secrets, "config:orders-2026", "config:orders-2027")).ShouldBe([Convert.ToHexString(first), Convert.ToHexString(second)]);
    }

    /// <summary>
    /// A shell can't export a variable with a hyphen in its name, but Docker and ECS can set one. The prefix keeps this
    /// variable apart from everything else that runs in the process.
    /// </summary>
    [Fact]
    public async Task A_name_with_a_hyphen_is_read_from_an_environment_variable()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var prefix = $"T{Guid.NewGuid():N}_";
        var variable = prefix + "HookR__OutboundSecrets__orders-2027";
        Environment.SetEnvironmentVariable(variable, Whsec(key));
        try
        {
            var configuration = new ConfigurationBuilder().AddEnvironmentVariables(prefix).Build();
            using var provider = new ServiceCollection().AddLogging().AddHookROutboundSecrets(configuration).BuildServiceProvider();
            provider.GetRequiredService<IStartupValidator>().Validate();

            (await ResolveAsync(provider.GetRequiredService<IOutboundSecretProvider>(), "config:orders-2027")).ShouldBe([Convert.ToHexString(key)]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData]
    [InlineData("config:missing")]
    [InlineData("config:orders", "config:missing")]
    [InlineData("config:missing", "config:orders")]
    [InlineData("config:orders", "config:orders", "config:orders")]
    [InlineData("config:Orders")]
    [InlineData("orders")]
    [InlineData("vault:orders")]
    [InlineData("")]
    public async Task A_reference_that_cannot_be_resolved_gives_no_keys_at_all(params string[] references)
    {
        using var provider = Build(new() { [Section + "orders"] = Whsec(RandomNumberGenerator.GetBytes(32)) });

        (await ResolveAsync(provider.GetRequiredService<IOutboundSecretProvider>(), references)).ShouldBeNull();
    }

    [Fact]
    public async Task With_no_secrets_configured_startup_passes_and_nothing_resolves()
    {
        using var provider = Build([]);

        provider.GetRequiredService<IStartupValidator>().Validate();
        var secrets = provider.GetRequiredService<IOutboundSecretProvider>();
        (await ResolveAsync(secrets, "config:orders")).ShouldBeNull();
        await Should.ThrowAsync<ArgumentNullException>(async () => await secrets.ResolveAsync(null!, Ct));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(23)]
    [InlineData(65)]
    public void Startup_fails_for_a_key_of_the_wrong_length_and_names_only_the_reference(int length)
    {
        var value = Whsec(RandomNumberGenerator.GetBytes(length));

        var error = StartupError(new() { [Section + "orders"] = value });

        error.ShouldContain($"Outbound secret 'config:orders' has a key of {length} bytes; 24 to 64 are required.");
        error.ShouldNotContain(value);
        error.ShouldNotContain(value["whsec_".Length..]);
    }

    [Fact]
    public void Startup_fails_for_a_malformed_secret_and_names_only_the_reference()
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        var error = StartupError(new()
        {
            [Section + "no-prefix"] = key,
            [Section + "not-base64"] = "whsec_" + key + "!",
            [Section + "fine"] = "whsec_" + key,
        });

        error.ShouldContain("Outbound secret 'config:no-prefix' is not valid: A Standard Webhooks secret must start with whsec_.");
        error.ShouldContain("Outbound secret 'config:not-base64' is not valid:");
        error.ShouldNotContain("config:fine");
        error.ShouldNotContain(key);
    }

    [Fact]
    public void Startup_fails_for_a_name_with_no_value_or_with_settings_below_it()
    {
        var error = StartupError(new() { [Section + "empty"] = string.Empty, [Section + "nested:Value"] = Whsec(RandomNumberGenerator.GetBytes(32)) });

        error.ShouldContain("Outbound secret 'config:empty' is empty.");
        error.ShouldContain("Outbound secret 'config:nested' is empty.");
    }

    [Fact]
    public void Startup_fails_for_a_bad_name_without_repeating_it()
    {
        var value = Whsec(RandomNumberGenerator.GetBytes(32));

        var error = StartupError(new() { [Section + value] = "orders" });

        error.ShouldContain("HookR:OutboundSecrets: a name is not 1 to 100 lowercase letters, digits, or hyphens.");
        error.ShouldNotContain(value);
    }

    /// <summary>
    /// The attempt as the dispatcher runs it, with a sink that keeps the port's contract: no keys, no request. The HTTP
    /// sink (card P-11) tests the same on its own requests.
    /// </summary>
    [Fact]
    public async Task An_unknown_reference_fails_the_attempt_and_sends_nothing_and_no_path_logs_a_secret()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var tooShort = Whsec(RandomNumberGenerator.GetBytes(8));
        var logs = new CapturingLoggerProvider();
        var store = new TwoRowStore();
        var sink = new SigningSink("config:orders", "config:missing");
        using var provider = Build(new() { [Section + "orders"] = Whsec(key) }, services =>
        {
            services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
            services.AddSingleton<IOutboxStore>(store);
            services.AddSingleton<IOutboxSweepStore, EmptySweepStore>();
            services.AddSingleton<IDeliverySink>(provider =>
            {
                sink.Secrets = provider.GetRequiredService<IOutboundSecretProvider>();
                return sink;
            });
        });
        provider.GetRequiredService<IStartupValidator>().Validate();
        var service = provider.GetServices<IHostedService>().Single(s => s is DispatcherService);

        await service.StartAsync(Ct);
        await store.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await service.StopAsync(Ct);

        store.Outcomes.Select(outcome => (outcome.State, outcome.LastErrorCode))
            .ShouldBe([(DeliveryState.Delivered, null), (DeliveryState.Retrying, "secret_unavailable")], ignoreOrder: true);
        sink.Sent.ShouldBe(1, "the attempt whose secret is missing sent nothing");

        // The failed startup is logged as a host would log it.
        using var broken = Build(new() { [Section + "orders"] = tooShort }, services => services.AddLogging(logging => logging.AddProvider(logs)));
        var startup = Should.Throw<OptionsValidationException>(() => broken.GetRequiredService<IStartupValidator>().Validate());
#pragma warning disable CA1848, CA2254 // One test line, not a hot path.
        broken.GetRequiredService<ILogger<OutboundSecretTests>>().LogCritical(startup, startup.Message);
#pragma warning restore CA1848, CA2254

        logs.Entries.ShouldContain(entry => entry.Text.Contains("Dispatch pass", StringComparison.Ordinal));
        logs.Entries.ShouldContain(entry => entry.Text.Contains("config:orders", StringComparison.Ordinal));
        foreach (var secret in new[] { Convert.ToBase64String(key), Convert.ToHexString(key), tooShort["whsec_".Length..] })
        {
            logs.Entries.ShouldNotContain(entry => entry.Text.Contains(secret, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static string Whsec(byte[] key) => "whsec_" + Convert.ToBase64String(key);

    private static string StartupError(Dictionary<string, string?> settings)
    {
        using var provider = Build(settings);
        return Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate()).Message;
    }

    private static async Task<IEnumerable<string>?> ResolveAsync(IOutboundSecretProvider secrets, params string[] references) =>
        (await secrets.ResolveAsync(references, Ct))?.Select(key => Convert.ToHexString(key.Span));

    private static ServiceProvider Build(Dictionary<string, string?> settings, Action<IServiceCollection>? configure = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHookROutboundSecrets(configuration);
        if (configure is not null)
        {
            services.AddHookRDispatcher(configuration);
            configure(services);
        }

        return services.BuildServiceProvider();
    }

    /// <summary>Signs with the first reference on one row and the second on the other, and sends only with a key.</summary>
    private sealed class SigningSink(params string[] references) : IDeliverySink
    {
        private int _sent;
        private int _next = -1;

        public IOutboundSecretProvider Secrets { get; set; } = null!;

        public int Sent => _sent;

        public async Task<DeliveryAttemptResult> DeliverAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
        {
            var reference = references[Interlocked.Increment(ref _next)];
            if (await Secrets.ResolveAsync([reference], cancellationToken) is null)
            {
                return DeliveryAttemptResult.Failure(IOutboundSecretProvider.UnavailableErrorCode);
            }

            Interlocked.Increment(ref _sent);
            return DeliveryAttemptResult.Success;
        }
    }

    private sealed class EmptySweepStore : IOutboxSweepStore
    {
        public Task<SweepResult> SweepAsync(int maxCount, CancellationToken cancellationToken) => Task.FromResult(new SweepResult(0, 0));
    }

    /// <summary>Two due rows, then nothing.</summary>
    private sealed class TwoRowStore : IOutboxStore
    {
        private bool _claimed;

        public List<DeliveryOutcome> Outcomes { get; } = [];

        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<OutboxDelivery>> ClaimAsync(int maxCount, TimeSpan lease, int defaultMaxConcurrency, CancellationToken cancellationToken)
        {
            if (_claimed)
            {
                // The pass that finished both rows has logged by the time the next claim runs.
                Finished.TrySetResult();
                return Task.FromResult<IReadOnlyList<OutboxDelivery>>([]);
            }

            _claimed = true;
            var now = TimeProvider.System.GetUtcNow();
            return Task.FromResult<IReadOnlyList<OutboxDelivery>>([.. Enumerable.Range(0, 2).Select(_ => new OutboxDelivery(
                Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), DeliveryState.Leased, 1, now, now.Add(lease), Guid.NewGuid(), "key", null, now, null)
            {
                MaxAttempts = 10,
                MaxAge = TimeSpan.FromHours(24),
            })]);
        }

        public Task<bool> CompleteAsync(Guid deliveryId, Guid claimToken, DeliveryOutcome outcome, CancellationToken cancellationToken)
        {
            lock (Outcomes)
            {
                Outcomes.Add(outcome);
            }

            return Task.FromResult(true);
        }

        public Task<DestinationHealth> ReportOutcomeAsync(CircuitReport report, CircuitOptions options, Random random, CancellationToken cancellationToken) =>
            Task.FromResult(DestinationHealth.New(DestinationCircuit.KeyFor(report.SubscriptionId), DateTimeOffset.MaxValue));
    }
}
