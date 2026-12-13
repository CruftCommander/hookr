using HookR.Core.Verification;
using HookR.Verifiers.Tests.Fixtures;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace HookR.Verifiers.Tests;

public class GitHubVerifierTests
{
    private const string Header = "X-Hub-Signature-256";
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    private readonly VerifierFixture _fixture = VerifierFixture.Load("github-docs-hello-world");
    private readonly GitHubVerifier _verifier = new(new FakeTimeProvider(Now));

    [Fact]
    public void Scheme_is_github() => _verifier.Scheme.ShouldBe("github");

    [Fact]
    public void Verify_accepts_the_published_fixture()
    {
        var result = _verifier.Verify(_fixture.ToRequest(), _fixture.Secrets());

        result.ShouldBe(VerificationResult.Valid(0));
    }

    [Fact]
    public void Verify_accepts_uppercase_hex_digits()
    {
        var value = _fixture.Headers[Header];
        var request = WithHeaders((Header, "sha256=" + value["sha256=".Length..].ToUpperInvariant()));

        _verifier.Verify(request, _fixture.Secrets()).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void Verify_accepts_the_header_in_odd_casing()
    {
        var request = WithHeaders(("x-HUB-signature-256", _fixture.Headers[Header]));

        _verifier.Verify(request, _fixture.Secrets()).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void Verify_returns_SignatureMismatch_when_one_body_byte_changes()
    {
        var body = _fixture.Body.ToArray();
        body[0] ^= 0x01;

        Verify(body).Failure.ShouldBe(VerificationFailure.SignatureMismatch);
    }

    [Fact]
    public void Verify_returns_SignatureMismatch_for_the_wrong_secret() =>
        _verifier.Verify(_fixture.ToRequest(), [Secret(WrongKey())]).Failure.ShouldBe(VerificationFailure.SignatureMismatch);

    [Fact]
    public void Verify_returns_SignatureMismatch_for_an_empty_body() =>
        Verify([]).Failure.ShouldBe(VerificationFailure.SignatureMismatch);

    [Fact]
    public void Verify_returns_SignatureMismatch_for_a_truncated_body() =>
        Verify(_fixture.Body[..^1]).Failure.ShouldBe(VerificationFailure.SignatureMismatch);

    [Fact]
    public void Verify_returns_MissingSignature_when_the_header_is_absent() =>
        _verifier.Verify(WithHeaders(), _fixture.Secrets()).Failure.ShouldBe(VerificationFailure.MissingSignature);

    [Fact]
    public void Verify_returns_MissingSignature_when_only_the_legacy_SHA1_header_is_sent()
    {
        var request = WithHeaders(("X-Hub-Signature", "sha1=0123456789abcdef0123456789abcdef01234567"));

        _verifier.Verify(request, _fixture.Secrets()).Failure.ShouldBe(VerificationFailure.MissingSignature);
    }

    [Theory]
    [InlineData("757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e17")]          // no prefix
    [InlineData("sha1=757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e17")]     // wrong prefix
    [InlineData("SHA256=757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e17")]   // prefix in the wrong case
    [InlineData("sha256=zz7107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e17")]   // not hex
    [InlineData("sha256=757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e")]     // one byte short
    [InlineData("")]
    public void Verify_returns_MalformedSignature_for_a_malformed_value(string value) =>
        _verifier.Verify(WithHeaders((Header, value)), _fixture.Secrets()).Failure.ShouldBe(VerificationFailure.MalformedSignature);

    [Fact]
    public void Verify_reports_the_index_of_the_secret_that_matched()
    {
        var result = _verifier.Verify(_fixture.ToRequest(), [Secret(WrongKey()), Secret(_fixture.Secret)]);

        result.ShouldBe(VerificationResult.Valid(1));
    }

    [Fact]
    public void Verify_skips_an_expired_secret_even_when_it_would_match()
    {
        IReadOnlyList<SigningSecret> secrets = [Secret(_fixture.Secret, Now.AddSeconds(-1)), Secret(WrongKey())];

        _verifier.Verify(_fixture.ToRequest(), secrets).Failure.ShouldBe(VerificationFailure.SignatureMismatch);
    }

    [Fact]
    public void Verify_accepts_a_secret_that_expires_later()
    {
        IReadOnlyList<SigningSecret> secrets = [Secret(_fixture.Secret, Now.AddSeconds(1))];

        _verifier.Verify(_fixture.ToRequest(), secrets).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void Verify_returns_NoUsableSecret_when_the_list_is_empty() =>
        _verifier.Verify(_fixture.ToRequest(), []).Failure.ShouldBe(VerificationFailure.NoUsableSecret);

    [Fact]
    public void Verify_returns_NoUsableSecret_when_every_secret_has_expired() =>
        _verifier.Verify(_fixture.ToRequest(), [Secret(_fixture.Secret, Now)]).Failure.ShouldBe(VerificationFailure.NoUsableSecret);

    private VerificationResult Verify(byte[] body) =>
        _verifier.Verify(new WebhookRequest(body, _fixture.Headers, null), _fixture.Secrets());

    // The fixture's secret with its first byte changed: a test input built from the fixture, never a new expected value.
    private byte[] WrongKey()
    {
        var key = _fixture.Secret.ToArray();
        key[0] ^= 0x01;
        return key;
    }

    private static SigningSecret Secret(byte[] key, DateTimeOffset? expiresAt = null) => new(key, expiresAt);

    private WebhookRequest WithHeaders(params (string Name, string Value)[] headers)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers)
        {
            map[name] = value;
        }

        return new WebhookRequest(_fixture.Body, map, null);
    }
}
