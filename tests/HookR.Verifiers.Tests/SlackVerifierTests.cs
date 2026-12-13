using HookR.Core.Verification;
using HookR.Verifiers.Tests.Fixtures;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace HookR.Verifiers.Tests;

public class SlackVerifierTests
{
    private const string TimestampHeader = "X-Slack-Request-Timestamp";
    private const string SignatureHeader = "X-Slack-Signature";
    private const long SignedUnix = 1531420618;

    private static readonly DateTimeOffset SignedAt = DateTimeOffset.FromUnixTimeSeconds(SignedUnix);

    private readonly VerifierFixture _fixture = VerifierFixture.Load("slack-docs-slash-command");
    private readonly SlackVerifier _verifier;

    public SlackVerifierTests()
    {
        _fixture.VerifyAtUnix.ShouldBe(SignedUnix);
        _verifier = VerifierAt(SignedAt);
    }

    private string Signature => _fixture.Headers[SignatureHeader];

    [Fact]
    public void Scheme_is_slack() => _verifier.Scheme.ShouldBe("slack");

    [Fact]
    public void Verify_accepts_the_published_fixture_at_its_timestamp() =>
        _verifier.Verify(_fixture.ToRequest(), _fixture.Secrets()).ShouldBe(VerificationResult.Valid(0, SignedAt));

    [Theory]
    [InlineData(301)]
    [InlineData(-301)]
    public void Verify_returns_TimestampOutsideTolerance_when_the_clock_is_301_seconds_from_the_timestamp(int offsetSeconds) =>
        VerifierAt(SignedAt.AddSeconds(offsetSeconds)).Verify(_fixture.ToRequest(), _fixture.Secrets())
            .ShouldBe(VerificationResult.Failed(VerificationFailure.TimestampOutsideTolerance, SignedAt));

    [Theory]
    [InlineData(300)]
    [InlineData(-300)]
    public void Verify_accepts_the_fixture_at_exactly_300_seconds_from_the_timestamp(int offsetSeconds) =>
        VerifierAt(SignedAt.AddSeconds(offsetSeconds)).Verify(_fixture.ToRequest(), _fixture.Secrets())
            .IsValid.ShouldBeTrue();

    [Fact]
    public void Verify_applies_a_configured_tolerance()
    {
        var verifier = new SlackVerifier(
            new FakeTimeProvider(SignedAt.AddSeconds(61)), new SlackVerifierOptions { Tolerance = TimeSpan.FromSeconds(60) });

        verifier.Verify(_fixture.ToRequest(), _fixture.Secrets()).Failure.ShouldBe(VerificationFailure.TimestampOutsideTolerance);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_rejects_a_tolerance_that_is_not_positive(int seconds) =>
        Should.Throw<ArgumentOutOfRangeException>(
            () => new SlackVerifier(new FakeTimeProvider(), new SlackVerifierOptions { Tolerance = TimeSpan.FromSeconds(seconds) }));

    [Fact]
    public void Constructor_rejects_null_arguments()
    {
        Should.Throw<ArgumentNullException>(() => new SlackVerifier(null!, new SlackVerifierOptions()));
        Should.Throw<ArgumentNullException>(() => new SlackVerifier(new FakeTimeProvider(), null!));
    }

    [Fact]
    public void Verify_returns_MissingTimestamp_when_the_timestamp_header_is_absent() =>
        Verify((SignatureHeader, Signature)).Failure.ShouldBe(VerificationFailure.MissingTimestamp);

    [Theory]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("-1531420618")]
    [InlineData("1531420618.0")]
    [InlineData("999999999999999")] // past the last representable date
    public void Verify_returns_MalformedTimestamp_when_the_timestamp_is_not_a_Unix_time(string timestamp) =>
        Verify((SignatureHeader, Signature), (TimestampHeader, timestamp)).Failure.ShouldBe(VerificationFailure.MalformedTimestamp);

    [Fact]
    public void Verify_returns_MissingSignature_when_the_signature_header_is_absent() =>
        Verify((TimestampHeader, SignedUnix.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .Failure.ShouldBe(VerificationFailure.MissingSignature);

    [Theory]
    [InlineData("v1=a2114d57b48eac39b9ad189dd8316235a7b4a8d21a10bd27519666489c69b503")] // wrong version prefix
    [InlineData("a2114d57b48eac39b9ad189dd8316235a7b4a8d21a10bd27519666489c69b503")]    // no prefix
    [InlineData("v0=zz114d57b48eac39b9ad189dd8316235a7b4a8d21a10bd27519666489c69b503")] // not hex
    [InlineData("v0=a2114d57b48eac39b9ad189dd8316235a7b4a8d21a10bd27519666489c69b5")]   // one byte short
    public void Verify_returns_MalformedSignature_for_a_malformed_signature(string signature) =>
        Verify((SignatureHeader, signature), (TimestampHeader, _fixture.Headers[TimestampHeader]))
            .Failure.ShouldBe(VerificationFailure.MalformedSignature);

    [Fact]
    public void Verify_returns_SignatureMismatch_when_the_timestamp_is_changed_but_the_signature_is_not() =>
        Verify((SignatureHeader, Signature), (TimestampHeader, "1531420619")).Failure.ShouldBe(VerificationFailure.SignatureMismatch);

    [Fact]
    public void Verify_accepts_the_headers_in_odd_casing() =>
        Verify(("x-SLACK-signature", Signature), ("x-slack-REQUEST-timestamp", _fixture.Headers[TimestampHeader]))
            .IsValid.ShouldBeTrue();

    [Fact]
    public void Verify_returns_SignatureMismatch_when_one_body_byte_changes()
    {
        var body = _fixture.Body.ToArray();
        body[0] ^= 0x01;

        VerifyBody(body).ShouldBe(VerificationResult.Failed(VerificationFailure.SignatureMismatch, SignedAt));
    }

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
    public void Verify_skips_an_expired_secret_even_when_it_would_match()
    {
        IReadOnlyList<SigningSecret> secrets = [new(_fixture.Secret, SignedAt), new(WrongKey(), null)];

        _verifier.Verify(_fixture.ToRequest(), secrets).Failure.ShouldBe(VerificationFailure.SignatureMismatch);
    }

    [Fact]
    public void Verify_returns_NoUsableSecret_when_the_list_is_empty() =>
        _verifier.Verify(_fixture.ToRequest(), []).Failure.ShouldBe(VerificationFailure.NoUsableSecret);

    // FakeTimeProvider never moves backward, so each clock gets its own verifier.
    private static SlackVerifier VerifierAt(DateTimeOffset now) => new(new FakeTimeProvider(now), new SlackVerifierOptions());

    private VerificationResult Verify(params (string Name, string Value)[] headers)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers)
        {
            map[name] = value;
        }

        return _verifier.Verify(_fixture.ToRequest() with { Headers = map }, _fixture.Secrets());
    }

    private VerificationResult VerifyBody(byte[] body) =>
        _verifier.Verify(_fixture.ToRequest() with { Body = body }, _fixture.Secrets());

    // The fixture's secret with one byte changed: an input built from the fixture, never a new expected value.
    private byte[] WrongKey()
    {
        var key = _fixture.Secret.ToArray();
        key[0] ^= 0x01;
        return key;
    }
}
