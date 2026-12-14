using System.Text;
using HookR.Core.Dedup;
using HookR.Core.Envelope;
using HookR.Core.Verification;
using Shouldly;

namespace HookR.Core.Tests.Envelope;

public sealed class EventMetadataReaderTests
{
    [Fact]
    public void GitHub_joins_the_event_header_and_the_action() =>
        new GitHubEventMetadataReader().Read(Request("""{"action":"opened"}""", ("x-github-event", "pull_request")))
            .ShouldBe(new EventMetadata("pull_request.opened", null));

    [Theory]
    [InlineData("""{"zen":"Keep it logically awesome."}""")]
    [InlineData("""{"action":""}""")]
    [InlineData("not json")]
    public void GitHub_without_an_action_uses_the_event_header_alone(string body) =>
        new GitHubEventMetadataReader().Read(Request(body, ("X-GitHub-Event", "ping"))).ShouldBe(new EventMetadata("ping", null));

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void GitHub_without_an_event_header_names_nothing(string? header)
    {
        var request = header is null ? Request("""{"action":"opened"}""") : Request("""{"action":"opened"}""", ("X-GitHub-Event", header));

        new GitHubEventMetadataReader().Read(request).ShouldBe(EventMetadata.Empty);
    }

    [Fact]
    public void Shopify_writes_the_topic_with_dots_and_reads_the_trigger_time() =>
        new ShopifyEventMetadataReader().Read(Request("{}", ("X-Shopify-Topic", "orders/create"), ("X-Shopify-Triggered-At", "2026-12-13T11:59:58.123Z")))
            .ShouldBe(new EventMetadata("orders.create", new DateTimeOffset(2026, 12, 13, 11, 59, 58, 123, TimeSpan.Zero)));

    [Fact]
    public void Shopify_without_headers_names_nothing() =>
        new ShopifyEventMetadataReader().Read(Request("{}")).ShouldBe(EventMetadata.Empty);

    [Fact]
    public void Shopify_ignores_a_trigger_time_it_cannot_parse() =>
        new ShopifyEventMetadataReader().Read(Request("{}", ("X-Shopify-Topic", "app/uninstalled"), ("X-Shopify-Triggered-At", "yesterday")))
            .ShouldBe(new EventMetadata("app.uninstalled", null));

    [Fact]
    public void Stripe_reads_type_and_created() =>
        new StripeEventMetadataReader().Read(Request("""{"type":"invoice.paid","created":1533204620}"""))
            .ShouldBe(new EventMetadata("invoice.paid", DateTimeOffset.FromUnixTimeSeconds(1533204620)));

    [Theory]
    [InlineData("""{"type":"invoice.paid","created":"soon"}""")]
    [InlineData("""{"type":"invoice.paid","created":-5}""")]
    [InlineData("""{"type":"invoice.paid","created":99999999999999999}""")]
    [InlineData("""{"type":"invoice.paid"}""")]
    public void Stripe_ignores_a_created_value_that_is_not_a_Unix_time(string body) =>
        new StripeEventMetadataReader().Read(Request(body)).ShouldBe(new EventMetadata("invoice.paid", null));

    [Fact]
    public void Slack_prefers_the_inner_event_type_and_reads_event_time() =>
        new SlackEventMetadataReader().Read(Request("""{"type":"event_callback","event":{"type":"app_mention"},"event_time":1765627200}"""))
            .ShouldBe(new EventMetadata("app_mention", DateTimeOffset.FromUnixTimeSeconds(1765627200)));

    [Fact]
    public void Slack_falls_back_to_the_top_level_type() =>
        new SlackEventMetadataReader().Read(Request("""{"type":"app_rate_limited"}""")).ShouldBe(new EventMetadata("app_rate_limited", null));

    [Fact]
    public void A_Slack_slash_command_names_nothing() =>
        new SlackEventMetadataReader().Read(Request("token=x&command=%2Fdeploy")).ShouldBe(EventMetadata.Empty);

    [Fact]
    public void Standard_Webhooks_reads_type_and_timestamp() =>
        new StandardWebhooksEventMetadataReader().Read(Request("""{"type":"user.created","timestamp":"2022-11-03T20:26:10.344522Z","data":{}}"""))
            .ShouldBe(new EventMetadata("user.created", new DateTimeOffset(2022, 11, 3, 20, 26, 10, TimeSpan.Zero).AddTicks(3445220)));

    [Fact]
    public void Generic_HMAC_reads_a_configured_header() =>
        new GenericHmacEventMetadataReader("X-Event", null).Read(Request("{}", ("x-event", "build.finished"))).ShouldBe(new EventMetadata("build.finished", null));

    [Fact]
    public void Generic_HMAC_reads_a_configured_JSON_field() =>
        new GenericHmacEventMetadataReader(null, JsonFieldPath.Parse("$.kind")).Read(Request("""{"kind":"build.started"}""")).ShouldBe(new EventMetadata("build.started", null));

    [Fact]
    public void Generic_HMAC_with_nothing_configured_names_nothing() =>
        new GenericHmacEventMetadataReader(null, null).Read(Request("""{"type":"x"}""")).ShouldBe(EventMetadata.Empty);

    [Fact]
    public void Generic_HMAC_rejects_a_header_and_a_path_together() =>
        Should.Throw<ArgumentException>(() => new GenericHmacEventMetadataReader("X-Event", JsonFieldPath.Parse("$.type")));

    [Fact]
    public void Readers_reject_a_null_request()
    {
        IEventMetadataReader[] readers =
        [
            new GitHubEventMetadataReader(), new ShopifyEventMetadataReader(), new StripeEventMetadataReader(),
            new SlackEventMetadataReader(), new StandardWebhooksEventMetadataReader(), new GenericHmacEventMetadataReader(null, null),
        ];

        foreach (var reader in readers)
        {
            Should.Throw<ArgumentNullException>(() => reader.Read(null!));
        }
    }

    private static WebhookRequest Request(string body, params (string Name, string Value)[] headers) =>
        new(Encoding.UTF8.GetBytes(body), headers.ToDictionary(h => h.Name, h => h.Value, StringComparer.OrdinalIgnoreCase), null);
}
