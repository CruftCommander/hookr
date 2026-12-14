using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>
/// A bad source stops the host from starting, with the source named (card M3c-01). These tests run the startup
/// validator that <c>ValidateOnStart</c> registers, which is exactly what the host runs in <c>StartAsync</c>. They do not
/// start a <c>WebApplicationFactory</c> host: when a top-level-statements host fails to start, the factory can race the
/// host's own disposal and surface <c>ObjectDisposedException</c> instead of the validation error (seen once in CI on
/// PR 22), so a host-level assertion here would be flaky.
/// </summary>
public sealed class StartupTests
{
    [Theory]
    [InlineData("github", null, "Source 'orders': no signing secrets are configured.")]
    [InlineData("gitlab", "s", "Source 'orders': unknown verifier scheme 'gitlab'.")]
    public void Startup_fails_with_a_named_error(string scheme, string? secret, string expected)
    {
        var settings = new Dictionary<string, string?> { ["HookR:Sources:orders:Scheme"] = scheme };
        if (secret is not null)
        {
            settings["HookR:Sources:orders:Secrets:0:Value"] = secret;
        }

        var error = Should.Throw<OptionsValidationException>(() => ValidateStartup(settings));
        error.Message.ShouldContain(expected);
    }

    // Card M3c-02: a dedup header the signature does not cover would let a resent body carry a new id.
    [Fact]
    public void Startup_fails_for_a_Generic_HMAC_dedup_header_outside_the_signed_template()
    {
        var error = Should.Throw<OptionsValidationException>(() => ValidateStartup(new Dictionary<string, string?>
        {
            ["HookR:Sources:ci:Scheme"] = "generic-hmac",
            ["HookR:Sources:ci:Secrets:0:Value"] = Signing.NewSecret(),
            ["HookR:Sources:ci:GenericHmac:SignatureHeader"] = "X-Signature",
            ["HookR:Sources:ci:GenericHmac:ReplayProtection"] = "None",
            ["HookR:Sources:ci:DedupHeader"] = "X-Event-Id",
        }));
        error.Message.ShouldContain("Source 'ci': DedupHeader 'X-Event-Id' is not covered by the signed template");
    }

    [Fact]
    public void Startup_validation_passes_for_a_valid_source()
    {
        Should.NotThrow(() => ValidateStartup(new Dictionary<string, string?>
        {
            ["HookR:Sources:orders:Scheme"] = "github",
            ["HookR:Sources:orders:Secrets:0:Value"] = Signing.NewSecret(),
        }));
    }

    private static void ValidateStartup(IDictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHookRIngest(configuration);
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IStartupValidator>().Validate();
    }
}
