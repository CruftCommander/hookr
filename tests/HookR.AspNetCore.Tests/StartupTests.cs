using Microsoft.Extensions.Options;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>A bad source stops the host from starting, with the source named (card M3c-01).</summary>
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
}
