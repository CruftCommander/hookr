using System.Security.Cryptography;
using HookR.Core.Routing;
using Shouldly;

namespace HookR.Core.Tests.Routing;

/// <summary>Which names a subscription may store for its signing secrets (card P-10b).</summary>
public sealed class SigningSecretReferenceTests
{
    [Theory]
    [InlineData]
    [InlineData("config:orders-2027")]
    [InlineData("config:0", "config:orders")]
    public void None_one_or_two_names_are_valid(params string[] references) =>
        SigningSecretReference.Problem(references).ShouldBeNull();

    [Fact]
    public void A_name_has_at_most_100_characters()
    {
        SigningSecretReference.Problem(["config:" + new string('a', 100)]).ShouldBeNull();
        SigningSecretReference.Problem(["config:" + new string('a', 101)]).ShouldNotBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("config:")]
    [InlineData("config:-orders")]
    [InlineData("config:Orders")]
    [InlineData("config:orders_2027")]
    [InlineData("config:orders\n")]
    [InlineData(" config:orders")]
    [InlineData("Config:orders")]
    [InlineData("vault:orders")]
    [InlineData("orders")]
    [InlineData(null)]
    public void Any_other_name_is_refused_also_beside_a_valid_one(string? reference)
    {
        SigningSecretReference.Problem([reference!]).ShouldNotBeNull();
        SigningSecretReference.Problem(["config:orders", reference!]).ShouldNotBeNull();
    }

    [Fact]
    public void A_pasted_secret_is_refused_without_being_repeated()
    {
        var secret = "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        foreach (var pasted in new[] { secret, "config:" + secret })
        {
            var problem = SigningSecretReference.Problem([pasted]).ShouldNotBeNull();
            problem.ShouldNotContain(secret);
            problem.ShouldContain("not shown here");
        }
    }

    [Fact]
    public void Three_names_are_refused() =>
        SigningSecretReference.Problem(["config:a", "config:b", "config:c"]).ShouldBe("A subscription names at most 2 signing secrets.");
}
