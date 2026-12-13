using HookR.Verifiers.Tests.Fixtures;
using Shouldly;

namespace HookR.Verifiers.Tests;

public class VerifierFixtureTests
{
    [Fact]
    public void AllIds_lists_the_eight_published_fixtures() =>
        VerifierFixture.AllIds.ShouldBe(
        [
            "generic-hmac-rfc4231-tc2",
            "generic-hmac-rfc4231-tc6",
            "github-docs-hello-world",
            "shopify-derived-from-github-docs",
            "slack-docs-slash-command",
            "standard-webhooks-binary-payload",
            "standard-webhooks-sign-known-answer",
            "stripe-dotnet-event-test-signature",
        ]);

    // Byte counts as eng/ci/check_vectors.py decodes each body and secret.
    [Theory]
    [InlineData("generic-hmac-rfc4231-tc2", 28, 4)]
    [InlineData("generic-hmac-rfc4231-tc6", 54, 131)]
    [InlineData("github-docs-hello-world", 13, 26)]
    [InlineData("shopify-derived-from-github-docs", 13, 26)]
    [InlineData("slack-docs-slash-command", 362, 32)]
    [InlineData("standard-webhooks-binary-payload", 256, 24)]
    [InlineData("standard-webhooks-sign-known-answer", 20, 24)]
    [InlineData("stripe-dotnet-event-test-signature", 484, 14)]
    public void Load_decodes_body_and_secret_to_the_published_byte_counts(string id, int bodyBytes, int secretBytes)
    {
        var fixture = VerifierFixture.Load(id);

        fixture.Id.ShouldBe(id);
        fixture.Body.Length.ShouldBe(bodyBytes);
        fixture.Secret.Length.ShouldBe(secretBytes);
    }

    [Fact]
    public void Load_keeps_the_binary_body_as_raw_bytes()
    {
        var fixture = VerifierFixture.Load("standard-webhooks-binary-payload");

        fixture.Body.ShouldBe(Enumerable.Range(0, 256).Select(b => (byte)b).ToArray());
    }

    [Fact]
    public void Headers_ignore_case()
    {
        var fixture = VerifierFixture.Load("github-docs-hello-world");

        fixture.Headers.ShouldContainKey("x-HUB-signature-256");
    }

    [Fact]
    public void ToRequest_carries_the_fixture_body_and_headers()
    {
        var fixture = VerifierFixture.Load("slack-docs-slash-command");

        var request = fixture.ToRequest();

        request.Body.ToArray().ShouldBe(fixture.Body);
        request.Headers.ShouldBeSameAs(fixture.Headers);
        request.RequestUri.ShouldBeNull();
        fixture.VerifyAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1531420618));
    }

    [Fact]
    public void Load_throws_for_an_unknown_id() =>
        Should.Throw<ArgumentException>(() => VerifierFixture.Load("no-such-fixture"));
}
