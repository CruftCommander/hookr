using HookR.Core.Verification;
using HookR.Verifiers.Tests.Fixtures;
using Microsoft.Extensions.Options;
using Shouldly;

namespace HookR.Verifiers.Tests;

public class GenericHmacOptionsValidatorTests
{
    private readonly GenericHmacOptionsValidator _validator = new();

    [Fact]
    public void Validate_accepts_a_body_only_template_with_replay_protection_off() =>
        _validator.Validate(null, Valid()).Succeeded.ShouldBeTrue();

    [Fact]
    public void Validate_accepts_a_timestamped_template_with_replay_protection_left_unset() =>
        _validator.Validate(null, Timestamped()).Succeeded.ShouldBeTrue();

    [Fact]
    public void Validate_accepts_replay_protection_set_to_Timestamp_explicitly()
    {
        var options = Timestamped();
        options.ReplayProtection = ReplayProtection.Timestamp;

        _validator.Validate(null, options).Succeeded.ShouldBeTrue();
    }

    [Theory]
    [InlineData("{timestamp}")]
    [InlineData("")]
    public void Validate_fails_when_the_template_has_no_body(string template)
    {
        var options = Timestamped();
        options.Template = template;

        ShouldFailNaming(options, "Template", "{body}");
    }

    [Fact]
    public void Validate_fails_when_the_template_uses_timestamp_without_a_TimestampHeader()
    {
        var options = Valid();
        options.Template = "{timestamp}.{body}";

        ShouldFailNaming(options, "TimestampHeader", "{timestamp}");
    }

    [Fact]
    public void Validate_fails_when_a_TimestampHeader_is_set_but_the_template_has_no_timestamp()
    {
        var options = Timestamped();
        options.Template = "{body}";

        ShouldFailNaming(options, "TimestampHeader", "Template");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ReplayProtection.Timestamp)]
    public void Validate_fails_when_there_is_no_timestamp_and_ReplayProtection_is_not_explicitly_None(ReplayProtection? replay)
    {
        var options = Valid();
        options.ReplayProtection = replay;

        ShouldFailNaming(options, "ReplayProtection", "None");
    }

    [Fact]
    public void Validate_fails_when_ReplayProtection_is_None_but_a_TimestampHeader_is_set()
    {
        var options = Timestamped();
        options.ReplayProtection = ReplayProtection.None;

        ShouldFailNaming(options, "ReplayProtection", "TimestampHeader");
    }

    [Fact]
    public void Validate_fails_for_an_unknown_ReplayProtection_value()
    {
        var options = Valid();
        options.ReplayProtection = (ReplayProtection)7;

        ShouldFailNaming(options, "ReplayProtection");
    }

    [Theory]
    [InlineData("{id}.{body}", "{id}")]
    [InlineData("{Body}{body}", "{Body}")]
    public void Validate_fails_for_a_placeholder_other_than_timestamp_and_body(string template, string unknown)
    {
        var options = Valid();
        options.Template = template;

        ShouldFailNaming(options, "Template", unknown);
    }

    [Theory]
    [InlineData("{body}.")]
    [InlineData("{body}{body}")]
    public void Validate_fails_unless_body_appears_once_at_the_end(string template)
    {
        var options = Valid();
        options.Template = template;

        ShouldFailNaming(options, "Template", "once, at the end");
    }

    [Fact]
    public void Validate_fails_when_timestamp_appears_twice()
    {
        var options = Timestamped();
        options.Template = "{timestamp}.{timestamp}.{body}";

        ShouldFailNaming(options, "Template", "at most once");
    }

    [Fact]
    public void Validate_treats_a_null_template_as_missing_body()
    {
        var options = Valid();
        options.Template = null!;

        ShouldFailNaming(options, "Template", "{body}");
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Validate_fails_without_a_SignatureHeader(string header)
    {
        var options = Valid();
        options.SignatureHeader = header;

        ShouldFailNaming(options, "SignatureHeader");
    }

    [Fact]
    public void Validate_fails_for_an_unknown_Algorithm()
    {
        var options = Valid();
        options.Algorithm = (HmacAlgorithm)7;

        ShouldFailNaming(options, "Algorithm");
    }

    [Fact]
    public void Validate_fails_for_an_unknown_Encoding()
    {
        var options = Valid();
        options.Encoding = (SignatureEncoding)7;

        ShouldFailNaming(options, "Encoding");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Validate_fails_when_Tolerance_is_not_positive_and_timestamps_are_checked(int seconds)
    {
        var options = Timestamped();
        options.Tolerance = TimeSpan.FromSeconds(seconds);

        ShouldFailNaming(options, "Tolerance");
    }

    [Fact]
    public void Validate_ignores_Tolerance_when_replay_protection_is_off()
    {
        var options = Valid();
        options.Tolerance = TimeSpan.Zero;

        _validator.Validate(null, options).Succeeded.ShouldBeTrue();
    }

    [Fact]
    public void Validate_reports_every_failure_at_once()
    {
        var options = new GenericHmacOptions { Template = "x" };

        _validator.Validate(null, options).Failures!.Count().ShouldBe(3); // SignatureHeader, {body}, ReplayProtection
    }

    [Fact]
    public void Validate_rejects_null_options() =>
        Should.Throw<ArgumentNullException>(() => _validator.Validate(null, null!));

    [Fact]
    public void Options_default_to_SHA_256_hex_body_only_and_a_300_second_tolerance()
    {
        var options = new GenericHmacOptions();

        options.Algorithm.ShouldBe(HmacAlgorithm.Sha256);
        options.Encoding.ShouldBe(SignatureEncoding.Hex);
        options.Prefix.ShouldBeEmpty();
        options.Template.ShouldBe("{body}");
        options.TimestampHeader.ShouldBeNull();
        options.ReplayProtection.ShouldBeNull();
        options.Tolerance.ShouldBe(TimeSpan.FromSeconds(300));
    }

    [Fact]
    public void ValidateSecrets_rejects_RFC_4231_test_case_2s_4_byte_key()
    {
        var result = GenericHmacOptionsValidator.ValidateSecrets(VerifierFixture.Load("generic-hmac-rfc4231-tc2").Secrets());

        result.Failed.ShouldBeTrue();
        result.FailureMessage.ShouldContain("Secrets[0] is 4 bytes");
    }

    [Fact]
    public void ValidateSecrets_names_only_the_short_secret_by_position()
    {
        IReadOnlyList<SigningSecret> secrets = [new(new byte[32], null), new(new byte[31], null)];

        var result = GenericHmacOptionsValidator.ValidateSecrets(secrets);

        result.Failures!.ShouldHaveSingleItem().ShouldStartWith("Secrets[1] is 31 bytes");
    }

    [Fact]
    public void ValidateSecrets_accepts_32_bytes_and_RFC_4231_test_case_6s_131_byte_key()
    {
        IReadOnlyList<SigningSecret> secrets = [new(new byte[32], null), .. VerifierFixture.Load("generic-hmac-rfc4231-tc6").Secrets()];

        GenericHmacOptionsValidator.ValidateSecrets(secrets).Succeeded.ShouldBeTrue();
    }

    [Fact]
    public void ValidateSecrets_rejects_null() =>
        Should.Throw<ArgumentNullException>(() => GenericHmacOptionsValidator.ValidateSecrets(null!));

    private static GenericHmacOptions Valid() => new()
    {
        SignatureHeader = "X-Signature",
        ReplayProtection = ReplayProtection.None,
    };

    private static GenericHmacOptions Timestamped() => new()
    {
        SignatureHeader = "X-Signature",
        TimestampHeader = "X-Timestamp",
        Template = "{timestamp}.{body}",
    };

    private void ShouldFailNaming(GenericHmacOptions options, params string[] words)
    {
        var result = _validator.Validate(null, options);

        result.Failed.ShouldBeTrue();
        result.Failures!.ShouldContain(failure => words.All(word => failure.Contains(word, StringComparison.Ordinal)));
    }
}
