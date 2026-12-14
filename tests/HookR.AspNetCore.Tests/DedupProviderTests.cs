using System.Security.Cryptography;
using System.Text;
using HookR.Core.Dedup;
using HookR.Core.Verification;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>Each built-in scheme gets its own dedup key extractor (card M3c-02).</summary>
public sealed class DedupProviderTests
{
    public static TheoryData<string, Type> Schemes => new()
    {
        { "github", typeof(GitHubDedupKeyExtractor) },
        { "shopify", typeof(ShopifyDedupKeyExtractor) },
        { "stripe", typeof(StripeDedupKeyExtractor) },
        { "slack", typeof(SlackDedupKeyExtractor) },
        { "standard-webhooks", typeof(StandardWebhooksDedupKeyExtractor) },
        { "generic-hmac", typeof(GenericHmacDedupKeyExtractor) },
    };

    [Theory]
    [MemberData(nameof(Schemes))]
    public void Each_scheme_creates_its_own_extractor(string scheme, Type expected)
    {
        var provider = Providers().Single(p => p.Scheme == scheme);

        provider.CreateDedupKeyExtractor(new SourceOptions { Scheme = scheme }).ShouldBeOfType(expected);
        provider.ValidateDedup(new SourceOptions { Scheme = scheme }).ShouldBeEmpty();
    }

    [Fact]
    public void A_Generic_HMAC_source_with_a_JSON_path_keys_on_that_field()
    {
        const string body = """{"delivery":{"id":"d-7"}}""";
        var source = new SourceOptions { Scheme = "generic-hmac", DedupJsonPath = "$.delivery.id" };

        var keys = new GenericHmacVerifierProvider().CreateDedupKeyExtractor(source).Extract(Request(body), SHA256.HashData(Encoding.UTF8.GetBytes(body)));

        keys.ShouldBe(new DedupKeys("d-7", null));
    }

    [Fact]
    public void A_Generic_HMAC_source_with_a_header_keys_on_that_header()
    {
        const string body = "{}";
        var source = new SourceOptions { Scheme = "generic-hmac", DedupHeader = "X-Timestamp" };
        var request = new WebhookRequest(Encoding.UTF8.GetBytes(body), new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["x-timestamp"] = "1702468800" }, null);

        var keys = new GenericHmacVerifierProvider().CreateDedupKeyExtractor(source).Extract(request, SHA256.HashData(Encoding.UTF8.GetBytes(body)));

        keys.ShouldBe(new DedupKeys("1702468800", null));
    }

    [Fact]
    public void Dedup_methods_reject_a_null_source()
    {
        Should.Throw<ArgumentNullException>(() => new GenericHmacVerifierProvider().CreateDedupKeyExtractor(null!));
        Should.Throw<ArgumentNullException>(() => new GenericHmacVerifierProvider().ValidateDedup(null!).ToList());
        Should.Throw<ArgumentNullException>(() => new GitHubVerifierProvider().ValidateDedup(null!).ToList());
    }

    private static VerifierProvider[] Providers() =>
    [
        new GitHubVerifierProvider(), new ShopifyVerifierProvider(), new StripeVerifierProvider(),
        new SlackVerifierProvider(), new StandardWebhooksVerifierProvider(), new GenericHmacVerifierProvider(),
    ];

    private static WebhookRequest Request(string body) =>
        new(Encoding.UTF8.GetBytes(body), new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), null);
}
