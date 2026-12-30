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

    [Fact]
    public void A_Generic_HMAC_dedup_header_outside_the_signed_template_fails_startup()
    {
        var source = Generic(new string('k', 32));
        source.DedupHeader = "X-Event-Id";

        Failures(("ci", source)).ShouldHaveSingleItem()
            .ShouldStartWith("Source 'ci': DedupHeader 'X-Event-Id' is not covered by the signed template");
    }

    [Fact]
    public void A_Generic_HMAC_dedup_header_other_than_the_signed_timestamp_fails()
    {
        var source = TimestampedGeneric();
        source.DedupHeader = "X-Event-Id";

        Failures(("ci", source)).ShouldHaveSingleItem().ShouldContain("is not covered by the signed template");
    }

    [Fact]
    public void A_Generic_HMAC_dedup_header_that_the_template_signs_passes()
    {
        var source = TimestampedGeneric();
        source.DedupHeader = "x-timestamp"; // header names are case-insensitive

        Validate(("ci", source)).Succeeded.ShouldBeTrue();
    }

    [Fact]
    public void A_dedup_header_named_as_the_timestamp_header_fails_when_the_template_does_not_sign_it()
    {
        var source = TimestampedGeneric();
        source.GenericHmac.Template = "{body}";
        source.DedupHeader = "X-Timestamp";

        Failures(("ci", source)).ShouldContain(f => f.Contains("is not covered by the signed template", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("$.id")]
    [InlineData("$.data.event_id")]
    public void A_Generic_HMAC_dedup_JSON_path_passes(string path)
    {
        var source = Generic(new string('k', 32));
        source.DedupJsonPath = path;

        Validate(("ci", source)).Succeeded.ShouldBeTrue();
    }

    [Theory]
    [InlineData("id")]
    [InlineData("$")]
    [InlineData("$.items[0].id")]
    public void An_invalid_dedup_JSON_path_fails(string path)
    {
        var source = Generic(new string('k', 32));
        source.DedupJsonPath = path;

        Failures(("ci", source)).ShouldHaveSingleItem().ShouldStartWith($"Source 'ci': DedupJsonPath '{path}' is not a valid JSON field path");
    }

    [Fact]
    public void A_dedup_header_and_a_dedup_JSON_path_together_fail()
    {
        var source = TimestampedGeneric();
        source.DedupHeader = "X-Timestamp";
        source.DedupJsonPath = "$.id";

        Failures(("ci", source)).ShouldBe(["Source 'ci': set DedupHeader or DedupJsonPath, not both."]);
    }

    [Theory]
    [InlineData("github")]
    [InlineData("stripe")]
    public void Dedup_settings_on_a_provider_scheme_fail(string scheme)
    {
        var source = Source(scheme, scheme == "stripe" ? "whsec_x" : "s");
        if (scheme == "stripe")
        {
            source.DedupJsonPath = "$.id";
        }
        else
        {
            source.DedupHeader = "X-Id";
        }

        Failures(("orders", source)).ShouldHaveSingleItem()
            .ShouldBe($"Source 'orders': DedupHeader and DedupJsonPath apply only to the generic-hmac scheme; {scheme} takes its dedup key from the provider's event id.");
    }

    [Fact]
    public void Subject_key_paths_without_any_key_fail()
    {
        var source = Source("github", "s");
        source.SubjectKeyPaths.Add("$.sender.login");

        Failures(("ci", source)).ShouldBe(["SubjectKeys: a source sets SubjectKeyPaths, so at least one key is required under HookR:SubjectKeys:Keys."]);
    }

    [Fact]
    public void Subject_key_paths_with_a_valid_current_key_pass()
    {
        var source = Source("github", "s");
        source.SubjectKeyPaths.Add("$.sender.login");
        var options = Options(("ci", source));
        options.SubjectKeys.Keys["1"] = Convert.ToBase64String(new byte[32]);
        options.SubjectKeys.CurrentVersion = 1;

        Validator().Validate(null, options).Succeeded.ShouldBeTrue();
    }

    [Fact]
    public void Each_bad_subject_key_is_named_by_version_and_never_by_value()
    {
        var options = Options(("ci", Source("github", "s")));
        options.SubjectKeys.Keys["0"] = Convert.ToBase64String(new byte[32]);
        options.SubjectKeys.Keys["v2"] = Convert.ToBase64String(new byte[32]);
        options.SubjectKeys.Keys["3"] = "not*base64";
        options.SubjectKeys.Keys["4"] = Convert.ToBase64String(new byte[16]);
        options.SubjectKeys.CurrentVersion = 9;

        var failures = Validator().Validate(null, options).Failures!.ToList();

        failures.ShouldBe(
        [
            "SubjectKeys: key version '0' must be a positive whole number.",
            "SubjectKeys: key version 'v2' must be a positive whole number.",
            "SubjectKeys: key version 3 is not valid base64.",
            "SubjectKeys: key version 4 is 16 bytes; at least 32 are required.",
            "SubjectKeys: CurrentVersion must name one of the configured key versions.",
        ]);
        failures.ShouldNotContain(f => f.Contains("not*base64", StringComparison.Ordinal));
    }

    [Fact]
    public void A_missing_current_version_fails()
    {
        var options = Options(("ci", Source("github", "s")));
        options.SubjectKeys.Keys["1"] = Convert.ToBase64String(new byte[32]);

        Validator().Validate(null, options).Failures.ShouldBe(["SubjectKeys: CurrentVersion must name one of the configured key versions."]);
    }

    [Fact]
    public void Invalid_resource_version_subject_key_and_exclusion_paths_fail_by_position()
    {
        var source = Source("github", "s");
        source.ResourceVersionJsonPath = "updated";
        source.SubjectKeyPaths.Add("$.ok");
        source.SubjectKeyPaths.Add("$.items[0]");
        source.CardDetectionExcludedPaths.Add("$.data.id");
        source.CardDetectionExcludedPaths.Add(" ");
        source.CardDetectionExcludedPaths.Add("data.id");
        var options = Options(("ci", source));
        options.SubjectKeys.Keys["1"] = Convert.ToBase64String(new byte[32]);
        options.SubjectKeys.CurrentVersion = 1;

        Validator().Validate(null, options).Failures.ShouldBe(
        [
            "Source 'ci': ResourceVersionJsonPath 'updated' is not a valid JSON field path.",
            "Source 'ci': SubjectKeyPaths[1] '$.items[0]' is not a valid JSON field path.",
            "Source 'ci': CardDetectionExcludedPaths[1] must be a field path as a rejection reports it, starting with $.",
            "Source 'ci': CardDetectionExcludedPaths[2] must be a field path as a rejection reports it, starting with $.",
        ]);
    }

    [Theory]
    [InlineData("$.line_items[*].id")]
    [InlineData("$[*]")]
    [InlineData("$.a[*].b[0]['card number'][*]")]
    [InlineData("$['it\\'s'][*]['back\\\\slash']")]
    [InlineData("$['*']")]          // a * in a quoted name is part of the name
    [InlineData("$['a[*]b'].id")]
    public void A_card_check_exclusion_may_use_a_star_as_an_array_index_or_in_a_quoted_name(string path)
    {
        var source = Source("github", "s");
        source.CardDetectionExcludedPaths.Add(path);

        Validate(("ci", source)).Succeeded.ShouldBeTrue();
    }

    [Theory]
    [InlineData("$.*")]
    [InlineData("$.a[*")]
    [InlineData("$.a*")]
    [InlineData("$*")]
    [InlineData("$.a*]")]
    [InlineData("$.a[**]")]
    [InlineData("$.a[1*]")]
    [InlineData("$.a[*]id")]
    [InlineData("$.line-items[*].id")]   // a rejection reports this name quoted, so this entry would never match
    [InlineData("$.a[*].id\n")]
    [InlineData("$['a'b*']")]
    public void A_card_check_exclusion_with_a_star_anywhere_else_fails(string path)
    {
        var source = Source("github", "s");
        source.CardDetectionExcludedPaths.Add("$.ok[*]");
        source.CardDetectionExcludedPaths.Add(path);

        Failures(("ci", source)).ShouldBe([$"Source 'ci': CardDetectionExcludedPaths[1] '{path}' is not a valid field path: write * only as [*], for any array index, and every other part as a rejection reports it."]);
    }

    [Fact]
    public void Event_type_settings_on_a_provider_scheme_fail()
    {
        var source = Source("github", "s");
        source.EventTypeHeader = "X-Type";

        Failures(("ci", source)).ShouldBe(["Source 'ci': EventTypeHeader and EventTypeJsonPath apply only to the generic-hmac scheme; github sends its own event type."]);
    }

    [Theory]
    [InlineData("X-Type", "$.type", "Source 'ci': set EventTypeHeader or EventTypeJsonPath, not both.")]
    [InlineData(" ", null, "Source 'ci': EventTypeHeader must not be blank.")]
    [InlineData(null, "type", "Source 'ci': EventTypeJsonPath 'type' is not a valid JSON field path: use $ followed by .name segments, for example $.type.")]
    public void Invalid_Generic_HMAC_event_type_settings_fail(string? header, string? path, string expected)
    {
        var source = Generic(new string('k', 32));
        source.EventTypeHeader = header;
        source.EventTypeJsonPath = path;

        Failures(("ci", source)).ShouldBe([expected]);
    }

    [Theory]
    [InlineData("X-Type", null)]
    [InlineData(null, "$.type")]
    public void Valid_Generic_HMAC_event_type_settings_pass(string? header, string? path)
    {
        var source = Generic(new string('k', 32));
        source.EventTypeHeader = header;
        source.EventTypeJsonPath = path;

        Validate(("ci", source)).Succeeded.ShouldBeTrue();
    }

    private static SourceOptionsValidator Validator() => new(Providers, TimeProvider.System);

    private static HookROptions Options(params (string Name, SourceOptions Source)[] sources)
    {
        var options = new HookROptions();
        foreach (var (name, source) in sources)
        {
            options.Sources[name] = source;
        }

        return options;
    }

    private static SourceOptions TimestampedGeneric()
    {
        var source = Source("generic-hmac", new string('k', 32));
        source.GenericHmac.SignatureHeader = "X-Signature";
        source.GenericHmac.TimestampHeader = "X-Timestamp";
        source.GenericHmac.Template = "{timestamp}.{body}";
        return source;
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
