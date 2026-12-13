using HookR.Core.Verification;
using HookR.Verifiers.Tests.Fixtures;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace HookR.Verifiers.Tests;

public class StandardWebhooksVerifierTests
{
    private const string IdHeader = "webhook-id";
    private const string TimestampHeader = "webhook-timestamp";
    private const string SignatureHeader = "webhook-signature";
    private const long SignedUnix = 1614265330; // the fixtures' webhook-timestamp and verifyAtUnix

    private static readonly DateTimeOffset SignedAt = DateTimeOffset.FromUnixTimeSeconds(SignedUnix);

    private readonly VerifierFixture _fixture = VerifierFixture.Load("standard-webhooks-sign-known-answer");
    private readonly StandardWebhooksVerifier _verifier = VerifierAt(SignedAt);

    private string V1 => _fixture.Headers[SignatureHeader]["v1,".Length..];

    [Fact]
    public void Scheme_is_standard_webhooks() => _verifier.Scheme.ShouldBe("standard-webhooks");

    [Theory]
    [InlineData("standard-webhooks-sign-known-answer")]
    [InlineData("standard-webhooks-binary-payload")] // not valid UTF-8: the body is signed as raw bytes
    public void Verify_accepts_the_published_fixture_at_its_timestamp(string id)
    {
        var fixture = VerifierFixture.Load(id);

        var result = VerifierAt(fixture.VerifyAt!.Value).Verify(fixture.ToRequest(), fixture.Secrets());

        result.ShouldBe(VerificationResult.Valid(0, SignedAt));
    }

    [Theory]
    [InlineData(301)]
    [InlineData(-301)]
    public void Verify_returns_TimestampOutsideTolerance_when_the_clock_is_301_seconds_from_the_timestamp(int offsetSeconds)
    {
        var result = VerifierAt(SignedAt.AddSeconds(offsetSeconds)).Verify(_fixture.ToRequest(), _fixture.Secrets());

        result.ShouldBe(VerificationResult.Failed(VerificationFailure.TimestampOutsideTolerance, SignedAt));
    }

    [Theory]
    [InlineData(300)]
    [InlineData(-300)]
    public void Verify_accepts_the_fixture_at_exactly_300_seconds_from_the_timestamp(int offsetSeconds) =>
        VerifierAt(SignedAt.AddSeconds(offsetSeconds)).Verify(_fixture.ToRequest(), _fixture.Secrets()).IsValid.ShouldBeTrue();

    [Fact]
    public void Verify_applies_a_configured_tolerance()
    {
        var options = new StandardWebhooksVerifierOptions { Tolerance = TimeSpan.FromSeconds(60) };
        var verifier = new StandardWebhooksVerifier(new FakeTimeProvider(SignedAt.AddSeconds(61)), options);

        verifier.Verify(_fixture.ToRequest(), _fixture.Secrets()).Failure.ShouldBe(VerificationFailure.TimestampOutsideTolerance);
    }

    [Fact]
    public void Options_default_to_a_300_second_tolerance() =>
        new StandardWebhooksVerifierOptions().Tolerance.ShouldBe(TimeSpan.FromSeconds(300));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_rejects_a_tolerance_that_is_not_positive(int seconds) =>
        Should.Throw<ArgumentOutOfRangeException>(() => new StandardWebhooksVerifier(
            TimeProvider.System, new StandardWebhooksVerifierOptions { Tolerance = TimeSpan.FromSeconds(seconds) }));

    [Fact]
    public void Constructor_rejects_null_arguments()
    {
        Should.Throw<ArgumentNullException>(() => new StandardWebhooksVerifier(null!, new StandardWebhooksVerifierOptions()));
        Should.Throw<ArgumentNullException>(() => new StandardWebhooksVerifier(TimeProvider.System, null!));
    }

    [Fact]
    public void Verify_accepts_a_valid_v1_after_an_entry_of_another_version() =>
        VerifySignature($"v2a,abc v1,{V1}").IsValid.ShouldBeTrue();

    [Fact]
    public void Verify_returns_MissingSignature_when_only_a_v1a_entry_is_present() =>
        VerifySignature($"v1a,{V1}").Failure.ShouldBe(VerificationFailure.MissingSignature);

    [Theory]
    [InlineData("v1")] // no comma
    [InlineData("V1,{0}")] // the version is case-sensitive
    [InlineData("v,{0}")]
    public void Verify_returns_MissingSignature_when_no_entry_is_exactly_v1(string format) =>
        VerifySignature(string.Format(System.Globalization.CultureInfo.InvariantCulture, format, V1))
            .Failure.ShouldBe(VerificationFailure.MissingSignature);

    [Fact]
    public void Verify_returns_MissingSignature_when_the_signature_header_is_absent() =>
        VerifyHeaders(Headers((IdHeader, Id), (TimestampHeader, Timestamp))).Failure.ShouldBe(VerificationFailure.MissingSignature);

    [Fact]
    public void Verify_returns_MissingSignature_when_webhook_id_is_absent_because_the_id_is_signed() =>
        VerifyHeaders(Headers((TimestampHeader, Timestamp), (SignatureHeader, Signature)))
            .Failure.ShouldBe(VerificationFailure.MissingSignature);

    [Fact]
    public void Verify_returns_MissingTimestamp_when_webhook_timestamp_is_absent() =>
        VerifyHeaders(Headers((IdHeader, Id), (SignatureHeader, Signature))).Failure.ShouldBe(VerificationFailure.MissingTimestamp);

    [Theory]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("-1614265330")]
    [InlineData("1614265330.5")]
    [InlineData("999999999999999")] // past the last representable date
    public void Verify_returns_MalformedTimestamp_when_webhook_timestamp_is_not_a_Unix_time(string timestamp) =>
        VerifyHeaders(Headers((IdHeader, Id), (TimestampHeader, timestamp), (SignatureHeader, Signature)))
            .Failure.ShouldBe(VerificationFailure.MalformedTimestamp);

    [Fact]
    public void Verify_trims_spaces_around_webhook_timestamp() =>
        VerifyHeaders(Headers((IdHeader, Id), (TimestampHeader, $" {Timestamp} "), (SignatureHeader, Signature)))
            .IsValid.ShouldBeTrue();

    [Theory]
    [InlineData("v1,!!!!")]
    [InlineData("v1,")]
    [InlineData("v1,AAAA")] // decodes, but not to 32 bytes
    public void Verify_returns_MalformedSignature_when_no_v1_decodes(string header) =>
        VerifySignature(header).Failure.ShouldBe(VerificationFailure.MalformedSignature);

    [Fact]
    public void Verify_accepts_when_any_of_several_v1_entries_matches() =>
        VerifySignature($"v1,!!!! v1,{Convert.ToBase64String(new byte[32])}  v1,{V1}").IsValid.ShouldBeTrue();

    [Fact]
    public void Verify_accepts_the_headers_in_odd_casing()
    {
        var headers = Headers(("WEBHOOK-ID", Id), ("Webhook-Timestamp", Timestamp), ("wEbHoOk-SiGnAtUrE", Signature));

        VerifyHeaders(headers).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void Verify_returns_SignatureMismatch_when_one_body_byte_changes()
    {
        var body = _fixture.Body.ToArray();
        body[^2] ^= 0x01;

        VerifyBody(body).ShouldBe(VerificationResult.Failed(VerificationFailure.SignatureMismatch, SignedAt));
    }

    [Fact]
    public void Verify_returns_SignatureMismatch_when_webhook_id_is_changed_but_the_signature_is_not() =>
        VerifyHeaders(Headers((IdHeader, Id + "x"), (TimestampHeader, Timestamp), (SignatureHeader, Signature)))
            .Failure.ShouldBe(VerificationFailure.SignatureMismatch);

    [Fact]
    public void Verify_returns_SignatureMismatch_when_the_timestamp_is_changed_but_the_signature_is_not() =>
        VerifyHeaders(Headers((IdHeader, Id), (TimestampHeader, (SignedUnix + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)), (SignatureHeader, Signature)))
            .Failure.ShouldBe(VerificationFailure.SignatureMismatch);

    [Fact]
    public void Verify_returns_SignatureMismatch_for_an_empty_body() =>
        VerifyBody([]).Failure.ShouldBe(VerificationFailure.SignatureMismatch);

    [Fact]
    public void Verify_returns_SignatureMismatch_for_a_truncated_body() =>
        VerifyBody(_fixture.Body[..^1]).Failure.ShouldBe(VerificationFailure.SignatureMismatch);

    [Fact]
    public void Verify_returns_SignatureMismatch_for_the_wrong_secret() =>
        _verifier.Verify(_fixture.ToRequest(), [new SigningSecret(WrongKey(), null)])
            .Failure.ShouldBe(VerificationFailure.SignatureMismatch);

    [Fact]
    public void Verify_reports_the_index_of_the_secret_that_matched() =>
        _verifier.Verify(_fixture.ToRequest(), [new SigningSecret(WrongKey(), null), new SigningSecret(_fixture.Secret, null)])
            .ShouldBe(VerificationResult.Valid(1, SignedAt));

    [Fact]
    public void Verify_reports_the_first_matching_secret_when_two_match() =>
        _verifier.Verify(_fixture.ToRequest(), [new SigningSecret(_fixture.Secret, null), new SigningSecret(_fixture.Secret, null)])
            .ShouldBe(VerificationResult.Valid(0, SignedAt));

    [Fact]
    public void Verify_skips_an_expired_secret_even_when_it_would_match()
    {
        IReadOnlyList<SigningSecret> secrets = [new(_fixture.Secret, SignedAt), new(WrongKey(), null)];

        _verifier.Verify(_fixture.ToRequest(), secrets).Failure.ShouldBe(VerificationFailure.SignatureMismatch);
    }

    [Fact]
    public void Verify_returns_NoUsableSecret_when_the_list_is_empty() =>
        _verifier.Verify(_fixture.ToRequest(), []).Failure.ShouldBe(VerificationFailure.NoUsableSecret);

    [Fact]
    public void Secret_Parse_returns_the_key_bytes_of_a_whsec_value() =>
        StandardWebhooksSecret.Parse(Whsec()).ShouldBe(_fixture.Secret);

    [Fact]
    public void Secret_Parse_result_verifies_the_fixture() =>
        _verifier.Verify(_fixture.ToRequest(), [new SigningSecret(StandardWebhooksSecret.Parse(Whsec()), null)])
            .IsValid.ShouldBeTrue();

    [Fact]
    public void Secret_Parse_rejects_a_value_without_the_whsec_prefix() =>
        Should.Throw<FormatException>(() => StandardWebhooksSecret.Parse(Convert.ToBase64String(_fixture.Secret)));

    [Fact]
    public void Secret_Parse_rejects_the_prefix_in_another_casing() =>
        Should.Throw<FormatException>(() => StandardWebhooksSecret.Parse("WHSEC_" + Convert.ToBase64String(_fixture.Secret)));

    [Fact]
    public void Secret_Parse_rejects_an_empty_key() =>
        Should.Throw<FormatException>(() => StandardWebhooksSecret.Parse("whsec_"));

    [Theory]
    [InlineData("!!!!")]
    [InlineData("abc")] // not a whole base64 quantum
    public void Secret_Parse_rejects_invalid_base64_without_echoing_it(string key)
    {
        var exception = Should.Throw<FormatException>(() => StandardWebhooksSecret.Parse("whsec_" + key));

        exception.Message.ShouldNotContain(key); // the value never reaches a log
    }

    [Fact]
    public void Secret_Parse_rejects_null() =>
        Should.Throw<ArgumentNullException>(() => StandardWebhooksSecret.Parse(null!));

    // FakeTimeProvider never moves backward, so each clock gets its own verifier.
    private static StandardWebhooksVerifier VerifierAt(DateTimeOffset now) =>
        new(new FakeTimeProvider(now), new StandardWebhooksVerifierOptions());

    private string Id => _fixture.Headers[IdHeader];

    private string Timestamp => _fixture.Headers[TimestampHeader];

    private string Signature => _fixture.Headers[SignatureHeader];

    // Rebuilt from the decoded fixture, so no secret literal sits in this file.
    private string Whsec() => "whsec_" + Convert.ToBase64String(_fixture.Secret);

    private VerificationResult VerifySignature(string value) =>
        VerifyHeaders(Headers((IdHeader, Id), (TimestampHeader, Timestamp), (SignatureHeader, value)));

    private VerificationResult VerifyHeaders(Dictionary<string, string> headers) =>
        _verifier.Verify(_fixture.ToRequest() with { Headers = headers }, _fixture.Secrets());

    private VerificationResult VerifyBody(byte[] body) =>
        _verifier.Verify(_fixture.ToRequest() with { Body = body }, _fixture.Secrets());

    // The fixture's secret with one byte changed: an input built from the fixture, never a new expected value.
    private byte[] WrongKey()
    {
        var key = _fixture.Secret.ToArray();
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
