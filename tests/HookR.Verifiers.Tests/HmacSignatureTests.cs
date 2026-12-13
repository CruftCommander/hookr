using System.Security.Cryptography;
using HookR.Core.Verification;
using HookR.Verifiers.Tests.Fixtures;
using Shouldly;

namespace HookR.Verifiers.Tests;

public class HmacSignatureTests
{
    [Theory]
    [InlineData("generic-hmac-rfc4231-tc2", HmacAlgorithm.Sha256, "sha256")]
    [InlineData("generic-hmac-rfc4231-tc2", HmacAlgorithm.Sha512, "sha512")]
    [InlineData("generic-hmac-rfc4231-tc6", HmacAlgorithm.Sha256, "sha256")]
    [InlineData("generic-hmac-rfc4231-tc6", HmacAlgorithm.Sha512, "sha512")]
    public void Compute_matches_the_RFC_4231_vectors(string id, HmacAlgorithm algorithm, string label)
    {
        var fixture = VerifierFixture.Load(id);

        var digest = HmacSignature.Compute(algorithm, fixture.Secret, fixture.Body);

        Convert.ToHexStringLower(digest).ShouldBe(fixture.ExpectedHex[label]);
    }

    [Fact]
    public void Compute_with_a_prefix_matches_the_MAC_of_the_joined_bytes()
    {
        var fixture = VerifierFixture.Load("generic-hmac-rfc4231-tc6");
        var split = 10;

        var digest = HmacSignature.Compute(
            HmacAlgorithm.Sha256, fixture.Secret, fixture.Body.AsSpan(0, split), fixture.Body.AsSpan(split));

        Convert.ToHexStringLower(digest).ShouldBe(fixture.ExpectedHex["sha256"]);
    }

    [Theory]
    [InlineData(HmacAlgorithm.Sha256, 32)]
    [InlineData(HmacAlgorithm.Sha512, 64)]
    public void DigestLength_returns_the_hash_size_in_bytes(HmacAlgorithm algorithm, int bytes) =>
        HmacSignature.DigestLength(algorithm).ShouldBe(bytes);

    [Fact]
    public void An_undefined_algorithm_throws_ArgumentOutOfRangeException()
    {
        var undefined = (HmacAlgorithm)99;

        Should.Throw<ArgumentOutOfRangeException>(() => HmacSignature.DigestLength(undefined));
        Should.Throw<ArgumentOutOfRangeException>(() => HmacSignature.Compute(undefined, [1], [2]));
    }

    [Fact]
    public void FixedTimeEquals_is_true_only_for_identical_digests()
    {
        byte[] digest = [1, 2, 3, 4];

        HmacSignature.FixedTimeEquals(digest, [1, 2, 3, 4]).ShouldBeTrue();
        HmacSignature.FixedTimeEquals(digest, [1, 2, 3, 5]).ShouldBeFalse();
        HmacSignature.FixedTimeEquals(digest, [1, 2, 3]).ShouldBeFalse();
    }

    [Fact]
    public void TryDecodeHex_accepts_lower_and_upper_case_digits()
    {
        var expected = VerifierFixture.Load("generic-hmac-rfc4231-tc6").ExpectedHex["sha256"];

        HmacSignature.TryDecodeHex(expected, 32, out var lower).ShouldBeTrue();
        HmacSignature.TryDecodeHex(expected.ToUpperInvariant(), 32, out var upper).ShouldBeTrue();

        Convert.ToHexStringLower(lower).ShouldBe(expected);
        upper.ShouldBe(lower);
    }

    [Theory]
    [InlineData("zz")]                    // not hex digits
    [InlineData("0g")]                    // one bad digit
    [InlineData("abc")]                   // odd length
    [InlineData("")]                      // empty
    [InlineData("abcd")]                  // two bytes where one is expected
    public void TryDecodeHex_returns_false_for_malformed_or_wrong_length_input(string text)
    {
        HmacSignature.TryDecodeHex(text, 1, out var digest).ShouldBeFalse();
        digest.ShouldBeEmpty();
    }

    [Fact]
    public void TryDecodeBase64_decodes_a_digest_of_the_expected_length()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);

        HmacSignature.TryDecodeBase64(Convert.ToBase64String(bytes), 32, out var digest).ShouldBeTrue();

        digest.ShouldBe(bytes);
    }

    [Theory]
    [InlineData("not base64 at all, but forty-four chars long")] // 44 chars, invalid characters
    [InlineData("AAAA")]                                          // valid base64, wrong length for 32 bytes
    [InlineData("")]                                              // empty
    public void TryDecodeBase64_returns_false_for_malformed_or_wrong_length_input(string text)
    {
        HmacSignature.TryDecodeBase64(text, 32, out var digest).ShouldBeFalse();
        digest.ShouldBeEmpty();
    }

    [Fact]
    public void TryDecodeBase64_returns_false_when_44_valid_characters_decode_to_33_bytes()
    {
        // 33 bytes encode to 44 characters with no padding, the same length as a padded 32-byte digest.
        var text = Convert.ToBase64String(RandomNumberGenerator.GetBytes(33));
        text.Length.ShouldBe(44);

        HmacSignature.TryDecodeBase64(text, 32, out var digest).ShouldBeFalse();
        digest.ShouldBeEmpty();
    }

    [Fact]
    public void MatchSecret_returns_the_index_of_the_first_usable_secret_that_matches()
    {
        var fixture = VerifierFixture.Load("generic-hmac-rfc4231-tc6");
        var signature = Convert.FromHexString(fixture.ExpectedHex["sha256"]);
        var now = DateTimeOffset.UnixEpoch;
        IReadOnlyList<SigningSecret> secrets =
        [
            new(fixture.Secret, now),          // expired: skipped even though it matches
            new(new byte[] { 1, 2, 3 }, null), // usable, does not match
            new(fixture.Secret, null),         // usable, matches
        ];

        var result = HmacSignature.MatchSecret(secrets, now, HmacAlgorithm.Sha256, [], fixture.Body, [[0], signature]);

        result.ShouldBe(VerificationResult.Valid(2));
    }

    [Fact]
    public void MatchSecret_returns_SignatureMismatch_with_the_signed_time_when_no_usable_secret_matches()
    {
        var signedAt = DateTimeOffset.FromUnixTimeSeconds(1);

        var result = HmacSignature.MatchSecret(
            [new SigningSecret(new byte[] { 1 }, null)], DateTimeOffset.UnixEpoch, HmacAlgorithm.Sha256, [], [], [[0]], signedAt);

        result.ShouldBe(VerificationResult.Failed(VerificationFailure.SignatureMismatch, signedAt));
    }

    [Fact]
    public void MatchSecret_returns_NoUsableSecret_when_every_secret_has_expired() =>
        HmacSignature.MatchSecret(
                [new SigningSecret(new byte[] { 1 }, DateTimeOffset.UnixEpoch)],
                DateTimeOffset.UnixEpoch, HmacAlgorithm.Sha256, [], [], [[0]])
            .Failure.ShouldBe(VerificationFailure.NoUsableSecret);
}
