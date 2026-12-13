using System.Globalization;
using HookR.Core.Verification;
using HookR.Verifiers.Tests.Fixtures;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace HookR.Verifiers.Tests;

public class GenericHmacVerifierTests
{
    private const string SignatureHeader = "X-Signature";
    private const string SlackSignatureHeader = "X-Slack-Signature";
    private const string SlackTimestampHeader = "X-Slack-Request-Timestamp";

    private readonly VerifierFixture _tc6 = VerifierFixture.Load("generic-hmac-rfc4231-tc6");
    private readonly VerifierFixture _slack = VerifierFixture.Load("slack-docs-slash-command");
    private readonly VerifierFixture _github = VerifierFixture.Load("github-docs-hello-world");

    private DateTimeOffset SlackSignedAt => _slack.VerifyAt!.Value;

    [Fact]
    public void Scheme_is_generic_hmac() => BodyOnly(HmacAlgorithm.Sha256).Scheme.ShouldBe("generic-hmac");

    [Theory]
    [InlineData(HmacAlgorithm.Sha256, "sha256")]
    [InlineData(HmacAlgorithm.Sha512, "sha512")]
    public void Verify_accepts_RFC_4231_test_case_6_as_hex(HmacAlgorithm algorithm, string hash)
    {
        var result = BodyOnly(algorithm).Verify(Tc6Request(_tc6.ExpectedHex[hash]), _tc6.Secrets());

        result.ShouldBe(VerificationResult.Valid(0));
    }

    [Theory]
    [InlineData(HmacAlgorithm.Sha256, "sha256")]
    [InlineData(HmacAlgorithm.Sha512, "sha512")]
    public void Verify_accepts_RFC_4231_test_case_6_as_base64(HmacAlgorithm algorithm, string hash)
    {
        var verifier = BodyOnly(algorithm, encoding: SignatureEncoding.Base64);
        var base64 = Convert.ToBase64String(Convert.FromHexString(_tc6.ExpectedHex[hash]));

        verifier.Verify(Tc6Request(base64), _tc6.Secrets()).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void Verify_accepts_an_uppercase_hex_signature() =>
        BodyOnly(HmacAlgorithm.Sha256).Verify(Tc6Request(_tc6.ExpectedHex["sha256"].ToUpperInvariant()), _tc6.Secrets())
            .IsValid.ShouldBeTrue();

    [Fact]
    public void Verify_accepts_the_Slack_fixture_when_configured_as_Slack()
    {
        var result = SlackStyle(SlackSignedAt).Verify(_slack.ToRequest(), _slack.Secrets());

        result.ShouldBe(VerificationResult.Valid(0, SlackSignedAt));
    }

    [Fact]
    public void The_Slack_fixture_secret_passes_the_secret_check() =>
        GenericHmacOptionsValidator.ValidateSecrets(_slack.Secrets()).Succeeded.ShouldBeTrue();

    [Fact]
    public void Verify_accepts_the_GitHub_fixture_when_configured_as_GitHub()
    {
        // Built directly: the published GitHub secret is 26 bytes, below the 32-byte minimum that ValidateSecrets enforces.
        var verifier = new GenericHmacVerifier(TimeProvider.System, new GenericHmacOptions
        {
            SignatureHeader = "X-Hub-Signature-256",
            Prefix = "sha256=",
            ReplayProtection = ReplayProtection.None,
        });

        verifier.Verify(_github.ToRequest(), _github.Secrets()).ShouldBe(VerificationResult.Valid(0));
    }

    [Theory]
    [InlineData(301)]
    [InlineData(-301)]
    public void Verify_returns_TimestampOutsideTolerance_when_the_clock_is_301_seconds_from_the_timestamp(int offsetSeconds) =>
        SlackStyle(SlackSignedAt.AddSeconds(offsetSeconds)).Verify(_slack.ToRequest(), _slack.Secrets())
            .ShouldBe(VerificationResult.Failed(VerificationFailure.TimestampOutsideTolerance, SlackSignedAt));

    [Theory]
    [InlineData(300)]
    [InlineData(-300)]
    public void Verify_accepts_at_exactly_300_seconds_from_the_timestamp(int offsetSeconds) =>
        SlackStyle(SlackSignedAt.AddSeconds(offsetSeconds)).Verify(_slack.ToRequest(), _slack.Secrets()).IsValid.ShouldBeTrue();

    [Fact]
    public void Verify_applies_a_configured_tolerance() =>
        SlackStyle(SlackSignedAt.AddSeconds(61), TimeSpan.FromSeconds(60)).Verify(_slack.ToRequest(), _slack.Secrets())
            .Failure.ShouldBe(VerificationFailure.TimestampOutsideTolerance);

    [Fact]
    public void Verify_returns_MissingSignature_when_the_signature_header_is_absent() =>
        SlackStyle(SlackSignedAt).Verify(SlackRequest((SlackTimestampHeader, SlackTimestamp)), _slack.Secrets())
            .Failure.ShouldBe(VerificationFailure.MissingSignature);

    [Fact]
    public void Verify_returns_MissingTimestamp_when_the_timestamp_header_is_absent() =>
        SlackStyle(SlackSignedAt).Verify(SlackRequest((SlackSignatureHeader, SlackSignature)), _slack.Secrets())
            .Failure.ShouldBe(VerificationFailure.MissingTimestamp);

    [Theory]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("-1531420618")]
    [InlineData("1531420618.5")]
    public void Verify_returns_MalformedTimestamp_when_the_timestamp_is_not_a_Unix_time(string timestamp) =>
        SlackStyle(SlackSignedAt).Verify(SlackRequest((SlackSignatureHeader, SlackSignature), (SlackTimestampHeader, timestamp)), _slack.Secrets())
            .Failure.ShouldBe(VerificationFailure.MalformedTimestamp);

    [Theory]
    [InlineData("a2114d57")] // no prefix
    [InlineData("v0=zz")]
    [InlineData("v0=a2114d57b48eac39b9ad189dd8316235a7b4a8d21a10bd27519666489c69b5")] // one byte short
    public void Verify_returns_MalformedSignature_when_the_header_does_not_decode(string header) =>
        SlackStyle(SlackSignedAt).Verify(SlackRequest((SlackSignatureHeader, header), (SlackTimestampHeader, SlackTimestamp)), _slack.Secrets())
            .Failure.ShouldBe(VerificationFailure.MalformedSignature);

    [Fact]
    public void Verify_returns_MalformedSignature_for_invalid_base64() =>
        BodyOnly(HmacAlgorithm.Sha256, encoding: SignatureEncoding.Base64).Verify(Tc6Request("!!!!"), _tc6.Secrets())
            .Failure.ShouldBe(VerificationFailure.MalformedSignature);

    [Fact]
    public void Verify_trims_spaces_around_both_headers() =>
        SlackStyle(SlackSignedAt)
            .Verify(SlackRequest((SlackSignatureHeader, $" {SlackSignature} "), (SlackTimestampHeader, $" {SlackTimestamp} ")), _slack.Secrets())
            .IsValid.ShouldBeTrue();

    [Fact]
    public void Verify_accepts_the_headers_in_odd_casing() =>
        SlackStyle(SlackSignedAt)
            .Verify(SlackRequest(("x-SLACK-signature", SlackSignature), ("X-SLACK-REQUEST-TIMESTAMP", SlackTimestamp)), _slack.Secrets())
            .IsValid.ShouldBeTrue();

    [Fact]
    public void Verify_returns_SignatureMismatch_when_one_body_byte_changes()
    {
        var body = _slack.Body.ToArray();
        body[^2] ^= 0x01;

        SlackStyle(SlackSignedAt).Verify(_slack.ToRequest() with { Body = body }, _slack.Secrets())
            .ShouldBe(VerificationResult.Failed(VerificationFailure.SignatureMismatch, SlackSignedAt));
    }

    [Fact]
    public void Verify_returns_SignatureMismatch_when_the_timestamp_is_changed_but_the_signature_is_not()
    {
        var shifted = (long.Parse(SlackTimestamp, CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture);

        SlackStyle(SlackSignedAt).Verify(SlackRequest((SlackSignatureHeader, SlackSignature), (SlackTimestampHeader, shifted)), _slack.Secrets())
            .Failure.ShouldBe(VerificationFailure.SignatureMismatch);
    }

    [Fact]
    public void Verify_returns_SignatureMismatch_for_an_empty_body() =>
        BodyOnly(HmacAlgorithm.Sha256).Verify(Tc6Request(_tc6.ExpectedHex["sha256"]) with { Body = Array.Empty<byte>() }, _tc6.Secrets())
            .Failure.ShouldBe(VerificationFailure.SignatureMismatch);

    [Fact]
    public void Verify_returns_SignatureMismatch_for_a_truncated_body() =>
        BodyOnly(HmacAlgorithm.Sha256).Verify(Tc6Request(_tc6.ExpectedHex["sha256"]) with { Body = _tc6.Body.AsMemory(..^1) }, _tc6.Secrets())
            .Failure.ShouldBe(VerificationFailure.SignatureMismatch);

    [Fact]
    public void Verify_returns_SignatureMismatch_for_the_wrong_secret() =>
        BodyOnly(HmacAlgorithm.Sha256).Verify(Tc6Request(_tc6.ExpectedHex["sha256"]), [new SigningSecret(WrongKey(), null)])
            .Failure.ShouldBe(VerificationFailure.SignatureMismatch);

    [Fact]
    public void Verify_reports_the_index_of_the_secret_that_matched() =>
        BodyOnly(HmacAlgorithm.Sha256)
            .Verify(Tc6Request(_tc6.ExpectedHex["sha256"]), [new SigningSecret(WrongKey(), null), new SigningSecret(_tc6.Secret, null)])
            .ShouldBe(VerificationResult.Valid(1));

    [Fact]
    public void Verify_reports_the_first_matching_secret_when_two_match() =>
        BodyOnly(HmacAlgorithm.Sha256)
            .Verify(Tc6Request(_tc6.ExpectedHex["sha256"]), [new SigningSecret(_tc6.Secret, null), new SigningSecret(_tc6.Secret, null)])
            .ShouldBe(VerificationResult.Valid(0));

    [Fact]
    public void Verify_skips_an_expired_secret_even_when_it_would_match()
    {
        var verifier = new GenericHmacVerifier(new FakeTimeProvider(SlackSignedAt), SlackOptions());
        IReadOnlyList<SigningSecret> secrets = [new(_slack.Secret, SlackSignedAt), new(WrongKey(), null)];

        verifier.Verify(_slack.ToRequest(), secrets).Failure.ShouldBe(VerificationFailure.SignatureMismatch);
    }

    [Fact]
    public void Verify_returns_NoUsableSecret_when_the_list_is_empty() =>
        BodyOnly(HmacAlgorithm.Sha256).Verify(Tc6Request(_tc6.ExpectedHex["sha256"]), [])
            .Failure.ShouldBe(VerificationFailure.NoUsableSecret);

    [Fact]
    public void Constructor_rejects_options_that_fail_validation()
    {
        var exception = Should.Throw<OptionsValidationException>(() => new GenericHmacVerifier(TimeProvider.System, new GenericHmacOptions
        {
            SignatureHeader = SignatureHeader,
            Template = "{timestamp}",
            ReplayProtection = ReplayProtection.None,
        }));

        exception.Failures.ShouldContain(f => f.Contains("{body}", StringComparison.Ordinal));
    }

    [Fact]
    public void Constructor_rejects_null_arguments()
    {
        Should.Throw<ArgumentNullException>(() => new GenericHmacVerifier(null!, SlackOptions()));
        Should.Throw<ArgumentNullException>(() => new GenericHmacVerifier(TimeProvider.System, null!));
    }

    private string SlackSignature => _slack.Headers[SlackSignatureHeader];

    private string SlackTimestamp => _slack.Headers[SlackTimestampHeader];

    private static GenericHmacOptions SlackOptions(TimeSpan? tolerance = null) => new()
    {
        SignatureHeader = SlackSignatureHeader,
        Prefix = "v0=",
        TimestampHeader = SlackTimestampHeader,
        Template = "v0:{timestamp}:{body}",
        Tolerance = tolerance ?? SignedTimestamp.DefaultTolerance,
    };

    // FakeTimeProvider never moves backward, so each clock gets its own verifier.
    private static GenericHmacVerifier SlackStyle(DateTimeOffset now, TimeSpan? tolerance = null) =>
        new(new FakeTimeProvider(now), SlackOptions(tolerance));

    private static GenericHmacVerifier BodyOnly(HmacAlgorithm algorithm, SignatureEncoding encoding = SignatureEncoding.Hex) =>
        new(TimeProvider.System, new GenericHmacOptions
        {
            SignatureHeader = SignatureHeader,
            Algorithm = algorithm,
            Encoding = encoding,
            ReplayProtection = ReplayProtection.None,
        });

    private WebhookRequest Tc6Request(string signature) => new(_tc6.Body, Headers((SignatureHeader, signature)), RequestUri: null);

    private WebhookRequest SlackRequest(params (string Name, string Value)[] headers) => _slack.ToRequest() with { Headers = Headers(headers) };

    // The fixture's secret with one byte changed: an input built from the fixture, never a new expected value.
    private byte[] WrongKey()
    {
        var key = _slack.Secret.ToArray();
        key[0] ^= 0x01;
        return key;
    }

    private static Dictionary<string, string> Headers(params (string Name, string Value)[] headers)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers)
        {
            map[name] = value;
        }

        return map;
    }
}
