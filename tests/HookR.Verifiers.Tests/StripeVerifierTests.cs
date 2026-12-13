using HookR.Core.Verification;
using HookR.Verifiers.Tests.Fixtures;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace HookR.Verifiers.Tests;

public class StripeVerifierTests
{
    private const string Header = "Stripe-Signature";
    private const long SignedUnix = 1533204620; // the fixture's t

    private readonly VerifierFixture _fixture = VerifierFixture.Load("stripe-dotnet-event-test-signature");
    private readonly FakeTimeProvider _clock = new();
    private readonly StripeVerifier _verifier;

    public StripeVerifierTests()
    {
        _clock.SetUtcNow(_fixture.VerifyAt!.Value); // t + 100, as the SDK test does
        _verifier = new StripeVerifier(_clock, new StripeVerifierOptions());
    }

    private static readonly DateTimeOffset SignedAt = DateTimeOffset.FromUnixTimeSeconds(SignedUnix);

    private string V1 => Part("v1");

    private string V0 => Part("v0");

    [Fact]
    public void Scheme_is_stripe() => _verifier.Scheme.ShouldBe("stripe");

    [Fact]
    public void Verify_accepts_the_published_fixture_at_t_plus_100()
    {
        var result = _verifier.Verify(_fixture.ToRequest(), _fixture.Secrets());

        result.ShouldBe(VerificationResult.Valid(0, SignedAt));
    }

    [Theory]
    [InlineData(301)]
    [InlineData(-301)]
    public void Verify_returns_TimestampOutsideTolerance_when_the_clock_is_301_seconds_from_t(int offsetSeconds)
    {
        var result = VerifierAt(SignedAt.AddSeconds(offsetSeconds)).Verify(_fixture.ToRequest(), _fixture.Secrets());

        result.ShouldBe(VerificationResult.Failed(VerificationFailure.TimestampOutsideTolerance, SignedAt));
    }

    [Theory]
    [InlineData(300)]
    [InlineData(-300)]
    public void Verify_accepts_the_fixture_at_exactly_300_seconds_from_t(int offsetSeconds)
    {
        VerifierAt(SignedAt.AddSeconds(offsetSeconds)).Verify(_fixture.ToRequest(), _fixture.Secrets()).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void Verify_applies_a_configured_tolerance()
    {
        var verifier = new StripeVerifier(_clock, new StripeVerifierOptions { Tolerance = TimeSpan.FromSeconds(60) });

        verifier.Verify(_fixture.ToRequest(), _fixture.Secrets()).Failure.ShouldBe(VerificationFailure.TimestampOutsideTolerance);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_rejects_a_tolerance_that_is_not_positive(int seconds) =>
        Should.Throw<ArgumentOutOfRangeException>(
            () => new StripeVerifier(_clock, new StripeVerifierOptions { Tolerance = TimeSpan.FromSeconds(seconds) }));

    [Fact]
    public void Constructor_rejects_null_arguments()
    {
        Should.Throw<ArgumentNullException>(() => new StripeVerifier(null!, new StripeVerifierOptions()));
        Should.Throw<ArgumentNullException>(() => new StripeVerifier(_clock, null!));
    }

    [Fact]
    public void Verify_returns_MissingTimestamp_when_t_is_absent() =>
        VerifyHeader($"v1={V1}").Failure.ShouldBe(VerificationFailure.MissingTimestamp);

    [Theory]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("-1533204620")]
    [InlineData("1533204620.5")]
    [InlineData("999999999999999")] // past the last representable date
    public void Verify_returns_MalformedTimestamp_when_t_is_not_a_Unix_time(string t) =>
        VerifyHeader($"t={t},v1={V1}").Failure.ShouldBe(VerificationFailure.MalformedTimestamp);

    [Fact]
    public void Verify_returns_MissingSignature_when_v1_is_absent() =>
        VerifyHeader($"t={SignedUnix}").Failure.ShouldBe(VerificationFailure.MissingSignature);

    [Fact]
    public void Verify_returns_MissingSignature_when_only_v0_remains_proving_v0_is_ignored() =>
        VerifyHeader($"t={SignedUnix},v0={V0}").Failure.ShouldBe(VerificationFailure.MissingSignature);

    [Fact]
    public void Verify_returns_MissingSignature_when_the_header_is_absent() =>
        _verifier.Verify(_fixture.ToRequest() with { Headers = Headers() }, _fixture.Secrets())
            .Failure.ShouldBe(VerificationFailure.MissingSignature);

    [Theory]
    [InlineData("zz")]
    [InlineData("2220f87ef101a04665f11cdf770523143f875572008577fa0f20882ddb9cc3")] // one byte short
    public void Verify_returns_MalformedSignature_when_no_v1_decodes(string v1) =>
        VerifyHeader($"t={SignedUnix},v1={v1}").Failure.ShouldBe(VerificationFailure.MalformedSignature);

    [Fact]
    public void Verify_accepts_when_any_of_several_v1_entries_matches() =>
        VerifyHeader($"t={SignedUnix},v1=zz,v1={new string('0', 64)},v1={V1}").IsValid.ShouldBeTrue();

    [Fact]
    public void Verify_ignores_unknown_keys_spaces_and_parts_without_an_equals_sign() =>
        VerifyHeader($" t = {SignedUnix} , garbage , v9=x , v1 = {V1} ").IsValid.ShouldBeTrue();

    [Fact]
    public void Verify_accepts_the_header_in_odd_casing()
    {
        var request = _fixture.ToRequest() with { Headers = Headers(("sTRIPE-signature", _fixture.Headers[Header])) };

        _verifier.Verify(request, _fixture.Secrets()).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void Verify_returns_SignatureMismatch_when_one_body_byte_changes()
    {
        var body = _fixture.Body.ToArray();
        body[^2] ^= 0x01;

        VerifyBody(body).ShouldBe(VerificationResult.Failed(VerificationFailure.SignatureMismatch, SignedAt));
    }

    [Fact]
    public void Verify_returns_SignatureMismatch_when_the_timestamp_is_changed_but_the_signature_is_not() =>
        VerifyHeader($"t={SignedUnix + 1},v1={V1}").Failure.ShouldBe(VerificationFailure.SignatureMismatch);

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
        var now = _clock.GetUtcNow();
        IReadOnlyList<SigningSecret> secrets = [new(_fixture.Secret, now), new(WrongKey(), null)];

        _verifier.Verify(_fixture.ToRequest(), secrets).Failure.ShouldBe(VerificationFailure.SignatureMismatch);
    }

    [Fact]
    public void Verify_returns_NoUsableSecret_when_the_list_is_empty() =>
        _verifier.Verify(_fixture.ToRequest(), []).Failure.ShouldBe(VerificationFailure.NoUsableSecret);

    // FakeTimeProvider never moves backward, so a clock before t gets its own verifier.
    private static StripeVerifier VerifierAt(DateTimeOffset now) =>
        new(new FakeTimeProvider(now), new StripeVerifierOptions());

    private VerificationResult VerifyHeader(string value) =>
        _verifier.Verify(_fixture.ToRequest() with { Headers = Headers((Header, value)) }, _fixture.Secrets());

    private VerificationResult VerifyBody(byte[] body) =>
        _verifier.Verify(_fixture.ToRequest() with { Body = body }, _fixture.Secrets());

    private string Part(string key) =>
        _fixture.Headers[Header].Split(',').Single(p => p.StartsWith(key + "=", StringComparison.Ordinal))[(key.Length + 1)..];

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
