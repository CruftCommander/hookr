using System.Security.Cryptography;
using HookR.Core.Dedup;
using Shouldly;

namespace HookR.Core.Tests.Dedup;

public sealed class DedupKeysTests
{
    [Fact]
    public void BodyHash_is_sha256_and_the_lowercase_hex_of_the_hash()
    {
        var hash = SHA256.HashData("{}"u8);

        DedupKeys.BodyHash(hash).ShouldBe("sha256:44136fa355b3678a1146ad16f7e8649e94fb4fc21fe77e8310c060f61caaff8a");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    [InlineData(64)]
    public void BodyHash_rejects_a_value_that_is_not_32_bytes(int length) =>
        Should.Throw<ArgumentException>(() => DedupKeys.BodyHash(new byte[length]));

    [Theory]
    [InlineData("72d3162e-cc78-11e3-81ab-4c9367dc0958")]
    [InlineData("evt_1NG8Du2eZvKYlo2CUI79vXWy")]
    [InlineData("a")]
    public void A_printable_id_up_to_200_characters_is_usable(string id) =>
        DedupKeys.IsUsable(id).ShouldBeTrue();

    [Fact]
    public void An_id_of_exactly_200_characters_is_usable() =>
        DedupKeys.IsUsable(new string('d', 200)).ShouldBeTrue();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("tab\there")]
    [InlineData("nul\0")]
    public void A_missing_empty_or_control_character_id_is_not_usable(string? id) =>
        DedupKeys.IsUsable(id).ShouldBeFalse();

    [Fact]
    public void An_id_of_201_characters_is_not_usable() =>
        DedupKeys.IsUsable(new string('d', 201)).ShouldBeFalse();
}
