using System.Security.Cryptography;
using System.Text;
using HookR.Core.Dedup;
using HookR.Core.Verification;
using Shouldly;

namespace HookR.Core.Tests.Dedup;

public sealed class DedupKeyExtractorTests
{
    private const string Body = """{"id":"evt_1","event_id":"Ev01","action":"opened"}""";

    [Theory]
    [InlineData("X-GitHub-Delivery")]
    [InlineData("x-github-delivery")] // header names are case-insensitive
    public void GitHub_uses_the_delivery_header_and_the_body_hash_as_a_second_key(string header)
    {
        var keys = new GitHubDedupKeyExtractor().Extract(Request(Body, (header, "72d3162e-cc78-11e3-81ab-4c9367dc0958")), Hash(Body));

        keys.ShouldBe(new DedupKeys("72d3162e-cc78-11e3-81ab-4c9367dc0958", BodyHash(Body)));
    }

    [Fact]
    public void Shopify_uses_the_webhook_id_header_and_the_body_hash_as_a_second_key()
    {
        var keys = new ShopifyDedupKeyExtractor().Extract(Request(Body, ("X-Shopify-Webhook-Id", "b54557e4-bdd9-4b37-8a5f-bf7d70bcd043")), Hash(Body));

        keys.ShouldBe(new DedupKeys("b54557e4-bdd9-4b37-8a5f-bf7d70bcd043", BodyHash(Body)));
    }

    [Fact]
    public void Standard_Webhooks_uses_the_signed_webhook_id_header_alone()
    {
        var keys = new StandardWebhooksDedupKeyExtractor().Extract(Request(Body, ("webhook-id", "msg_p5jXN8AQM9LWM0D4loKWxJek")), Hash(Body));

        keys.ShouldBe(new DedupKeys("msg_p5jXN8AQM9LWM0D4loKWxJek", null));
    }

    [Fact]
    public void Stripe_uses_the_top_level_id_in_the_body() =>
        new StripeDedupKeyExtractor().Extract(Request(Body), Hash(Body)).ShouldBe(new DedupKeys("evt_1", null));

    [Fact]
    public void Slack_uses_the_top_level_event_id_in_the_body() =>
        new SlackDedupKeyExtractor().Extract(Request(Body), Hash(Body)).ShouldBe(new DedupKeys("Ev01", null));

    [Fact]
    public void A_Slack_slash_command_has_no_event_id_and_is_keyed_by_its_body_hash()
    {
        const string form = "token=x&command=%2Fdeploy&text=now";

        new SlackDedupKeyExtractor().Extract(Request(form), Hash(form)).ShouldBe(new DedupKeys(BodyHash(form), null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("long")]
    public void A_header_scheme_without_a_usable_id_falls_back_to_the_body_hash_and_keeps_the_second_key(string? delivery)
    {
        delivery = delivery == "long" ? new string('d', 201) : delivery;
        var request = delivery is null ? Request(Body) : Request(Body, ("X-GitHub-Delivery", delivery));

        new GitHubDedupKeyExtractor().Extract(request, Hash(Body)).ShouldBe(new DedupKeys(BodyHash(Body), BodyHash(Body)));
        new StandardWebhooksDedupKeyExtractor().Extract(request, Hash(Body)).ShouldBe(new DedupKeys(BodyHash(Body), null));
    }

    [Theory]
    [InlineData("""{"object":"event"}""")]         // no id
    [InlineData("""{"id":""}""")]
    [InlineData("""{"id":"a\u0000b"}""")]          // a control character the database cannot hold
    public void A_body_scheme_without_a_usable_id_falls_back_to_the_body_hash(string body) =>
        new StripeDedupKeyExtractor().Extract(Request(body), Hash(body)).ShouldBe(new DedupKeys(BodyHash(body), null));

    [Fact]
    public void Generic_HMAC_uses_a_configured_header()
    {
        var extractor = new GenericHmacDedupKeyExtractor("X-Timestamp", null);

        extractor.Extract(Request(Body, ("X-Timestamp", "1702468800")), Hash(Body)).ShouldBe(new DedupKeys("1702468800", null));
    }

    [Fact]
    public void Generic_HMAC_uses_a_configured_JSON_field()
    {
        JsonFieldPath.TryParse("$.event_id", out var path).ShouldBeTrue();

        new GenericHmacDedupKeyExtractor(null, path).Extract(Request(Body), Hash(Body)).ShouldBe(new DedupKeys("Ev01", null));
    }

    [Fact]
    public void Generic_HMAC_with_nothing_configured_is_keyed_by_the_body_hash() =>
        new GenericHmacDedupKeyExtractor(null, null).Extract(Request(Body), Hash(Body)).ShouldBe(new DedupKeys(BodyHash(Body), null));

    [Fact]
    public void Generic_HMAC_rejects_a_header_and_a_JSON_field_together()
    {
        JsonFieldPath.TryParse("$.id", out var path).ShouldBeTrue();

        Should.Throw<ArgumentException>(() => new GenericHmacDedupKeyExtractor("X-Id", path));
    }

    [Fact]
    public void Extractors_reject_a_null_request()
    {
        Should.Throw<ArgumentNullException>(() => new GitHubDedupKeyExtractor().Extract(null!, Hash(Body)));
        Should.Throw<ArgumentNullException>(() => new StripeDedupKeyExtractor().Extract(null!, Hash(Body)));
    }

    [Fact]
    public void A_derived_extractor_rejects_a_blank_header_name_or_an_invalid_path()
    {
        Should.Throw<ArgumentException>(() => new HeaderExtractor(" "));
        Should.Throw<ArgumentException>(() => new PathExtractor("id"));
        Should.Throw<ArgumentNullException>(() => new NullPathExtractor());
    }

    private static WebhookRequest Request(string body, params (string Name, string Value)[] headers) =>
        new(Encoding.UTF8.GetBytes(body), headers.ToDictionary(h => h.Name, h => h.Value, StringComparer.OrdinalIgnoreCase), null);

    private static byte[] Hash(string body) => SHA256.HashData(Encoding.UTF8.GetBytes(body));

    private static string BodyHash(string body) => "sha256:" + Convert.ToHexStringLower(Hash(body));

    private sealed class HeaderExtractor(string header) : HeaderDedupKeyExtractor(header, bodyHashIsSecondKey: false);

    private sealed class PathExtractor(string path) : JsonFieldDedupKeyExtractor(Path(path));

    private sealed class NullPathExtractor() : JsonFieldDedupKeyExtractor(null!);
}
