using Microsoft.Extensions.Options;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>A bad source stops the host from starting, with the source named (card M3c-01).</summary>
[Collection(HostTests.Name)]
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

        using var factory = new IngestFixture().Create(settings);

        var error = Should.Throw<OptionsValidationException>(() => factory.Server);
        error.Message.ShouldContain(expected);
    }

    // Card M3c-02: a dedup header the signature does not cover would let a resent body carry a new id.
    [Fact]
    public void Startup_fails_for_a_Generic_HMAC_dedup_header_outside_the_signed_template()
    {
        using var factory = new IngestFixture().Create(new Dictionary<string, string?>
        {
            ["HookR:Sources:ci:Scheme"] = "generic-hmac",
            ["HookR:Sources:ci:Secrets:0:Value"] = Signing.NewSecret(),
            ["HookR:Sources:ci:GenericHmac:SignatureHeader"] = "X-Signature",
            ["HookR:Sources:ci:GenericHmac:ReplayProtection"] = "None",
            ["HookR:Sources:ci:DedupHeader"] = "X-Event-Id",
        });

        var error = Should.Throw<OptionsValidationException>(() => factory.Server);
        error.Message.ShouldContain("Source 'ci': DedupHeader 'X-Event-Id' is not covered by the signed template");
    }
}
