using HookR.Verifiers;
using Microsoft.Extensions.Options;
using Shouldly;

namespace HookR.AspNetCore.Tests;

public sealed class SourceOptionsValidatorTests
{
    private static readonly VerifierProvider[] Providers =
    [
        new GitHubVerifierProvider(), new ShopifyVerifierProvider(), new StripeVerifierProvider(),
        new SlackVerifierProvider(), new StandardWebhooksVerifierProvider(), new GenericHmacVerifierProvider(),
    ];

    [Fact]
    public void A_valid_source_passes() =>
        Validate(("github", Source("github", "a-secret"))).Succeeded.ShouldBeTrue();

    [Fact]
    public void A_source_with_no_secrets_fails_with_a_named_error() =>
        Failures(("orders", Source("github"))).ShouldBe(["Source 'orders': no signing secrets are configured."]);

    [Fact]
    public void A_source_with_an_unknown_scheme_fails_with_a_named_error() =>
        Failures(("orders", Source("gitlab", "s"))).ShouldHaveSingleItem().ShouldStartWith("Source 'orders': unknown verifier scheme 'gitlab'.");

    [Theory]
    [InlineData("Orders")]
    [InlineData("-orders")]
    [InlineData("orders/1")]
    [InlineData("")]
    public void A_name_that_is_not_lowercase_letters_digits_or_hyphens_fails(string name) =>
        Failures((name, Source("github", "s"))).ShouldContain(f => f.Contains("lowercase letters, digits, or hyphens", StringComparison.Ordinal));

    [Fact]
    public void A_name_of_101_characters_fails() =>
        Failures((new string('a', 101), Source("github", "s"))).ShouldNotBeEmpty();

    [Fact]
    public void A_non_positive_body_cap_fails()
    {
        var source = Source("github", "s");
        source.MaxBodyBytes = 0;

        Failures(("orders", source)).ShouldBe(["Source 'orders': MaxBodyBytes must be positive."]);
    }

    [Fact]
    public void An_empty_secret_fails_by_position() =>
        Failures(("orders", Source("github", "ok", ""))).ShouldBe(["Source 'orders': secret 1 is empty."]);

    [Fact]
    public void A_malformed_Standard_Webhooks_secret_fails_without_echoing_it()
    {
        var failures = Failures(("orders", Source("standard-webhooks", "whsec_not*base64")));

        failures.ShouldHaveSingleItem().ShouldStartWith("Source 'orders': secret 0 is not a valid standard-webhooks secret:");
        failures[0].ShouldNotContain("not*base64");
    }

    [Fact]
    public void A_Generic_HMAC_secret_shorter_than_32_bytes_fails() =>
        Failures(("orders", Generic("short"))).ShouldHaveSingleItem().ShouldStartWith("Source 'orders': ");

    [Fact]
    public void Invalid_verifier_options_fail_with_the_scheme_named()
    {
        var stripe = Source("stripe", "whsec_x");
        stripe.Stripe.Tolerance = TimeSpan.Zero;
        var generic = Generic(new string('k', 32));
        generic.GenericHmac.SignatureHeader = string.Empty;

        Failures(("pay", stripe)).ShouldHaveSingleItem().ShouldStartWith("Source 'pay': invalid stripe options:");
        Failures(("ci", generic)).ShouldHaveSingleItem().ShouldStartWith("Source 'ci': invalid generic-hmac options:");
    }

    [Fact]
    public void Every_failure_of_every_source_is_reported()
    {
        var failures = Failures(("a", Source("github")), ("b", Source("nope", "s")));

        failures.Count.ShouldBe(2);
    }

    private static SourceOptions Source(string scheme, params string[] secrets)
    {
        var source = new SourceOptions { Scheme = scheme };
        foreach (var secret in secrets)
        {
            source.Secrets.Add(new SecretOptions { Value = secret });
        }

        return source;
    }

    private static SourceOptions Generic(string secret)
    {
        var source = Source("generic-hmac", secret);
        source.GenericHmac.SignatureHeader = "X-Signature";
        source.GenericHmac.ReplayProtection = ReplayProtection.None;
        return source;
    }

    private static ValidateOptionsResult Validate(params (string Name, SourceOptions Source)[] sources)
    {
        var options = new HookROptions();
        foreach (var (name, source) in sources)
        {
            options.Sources[name] = source;
        }

        return new SourceOptionsValidator(Providers, TimeProvider.System).Validate(null, options);
    }

    private static List<string> Failures(params (string Name, SourceOptions Source)[] sources) =>
        [.. Validate(sources).Failures ?? []];
}
