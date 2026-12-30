using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Mime;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudNative.CloudEvents;
using CloudNative.CloudEvents.SystemTextJson;
using HookR.Core.Envelope;
using HookR.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>The CloudEvents envelope, the card-number hook, the erasure index, and Problem Details (card M3c-03).</summary>
[Trait("Category", "Integration")]
[Collection(HostTests.Name)]
public sealed class EnvelopeIngestTests(IngestFixture fixture) : IClassFixture<IngestFixture>
{
    [Fact]
    public async Task A_posted_Stripe_fixture_is_a_valid_CloudEvents_1_0_envelope_and_its_bytes_are_stored_exactly()
    {
        var body = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", "verifiers", "stripe", "bodies", "event_test_signature.json"), Ct);

        using var response = await PostStripeAsync(body);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var stored = CapturedFor(body);
        var json = CloudEventEnvelope.From(stored).ToJson();
        var cloudEvent = new JsonEventFormatter().DecodeStructuredModeMessage(json, new ContentType("application/cloudevents+json"), extensionAttributes: null);

        cloudEvent.IsValid.ShouldBeTrue();
        cloudEvent.SpecVersion.ShouldBe(CloudEventsSpecVersion.V1_0);
        cloudEvent.Id.ShouldBe(stored.Id.ToString());
        cloudEvent.Source.ShouldBe(new Uri("/hooks/stripe", UriKind.Relative));
        cloudEvent.Type.ShouldBe("stripe.customer.created");
        cloudEvent.Time.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1533204620));
        cloudEvent.DataContentType.ShouldBe("application/json");
        stored.EnvelopeVersion.ShouldBe(CloudEventEnvelope.SchemaVersion);
        (await PayloadAsync(stored.Id)).ShouldBe(body);
    }

    [Fact]
    public async Task The_binary_Standard_Webhooks_fixture_is_stored_byte_for_byte_and_enveloped_as_base64()
    {
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", "verifiers", "standard-webhooks", "binary-payload.json"), Ct));
        var body = Convert.FromBase64String(document.RootElement.GetProperty("body").GetProperty("value").GetString()!);
        var id = "msg_" + Guid.NewGuid().ToString("N");
        var timestamp = IngestFixture.Now.ToUnixTimeSeconds();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/standard") { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.Add("webhook-id", id);
        request.Headers.Add("webhook-timestamp", timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add("webhook-signature", Signing.StandardWebhooks(fixture.StandardKey, id, timestamp, body));

        using var response = await fixture.Factory.CreateClient().SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var stored = CapturedFor(body);
        (await PayloadAsync(stored.Id)).ShouldBe(body);
        var cloudEvent = new JsonEventFormatter().DecodeStructuredModeMessage(CloudEventEnvelope.From(stored).ToJson(), new ContentType("application/cloudevents+json"), null);
        cloudEvent.IsValid.ShouldBeTrue();
        cloudEvent.Data.ShouldBe(body);
        cloudEvent.Type.ShouldBe("standard.webhook");
    }

    [Fact]
    public async Task A_body_holding_a_published_test_card_number_stores_no_payload_writes_a_rejection_and_returns_202()
    {
        var eventId = "evt_" + UniqueToken.New();
        var body = Encoding.UTF8.GetBytes($$$$"""{"id":"{{{{eventId}}}}","type":"charge.succeeded","data":{"object":{"note":"card 4242 4242 4242 4242"}}}""");
        using var counter = new CounterListener("hookr.card_data_rejections");

        using var response = await PostStripeAsync(body);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await CountAsync("SELECT count(*) FROM inbox_events WHERE body_sha256 = @p", SHA256.HashData(body))).ShouldBe(0);
        (await RejectionAsync(eventId)).ShouldBe(("stripe", eventId, "$.data.object.note", "card_number"));
        counter.Total("stripe").ShouldBe(1);
        fixture.Logs.Entries.ShouldNotContain(e => e.Text.Contains("4242", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_rejected_body_with_no_provider_id_records_a_null_event_id_and_its_body_hash_key()
    {
        var body = Encoding.UTF8.GetBytes("{\"type\":\"charge.succeeded\",\"note\":\"4242424242424242 " + UniqueToken.New() + "\"}");
        var hashKey = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(body));

        using var response = await PostStripeAsync(body);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await CountAsync("SELECT count(*) FROM card_data_rejections WHERE dedup_key = @p AND event_id IS NULL AND matched_field_path = '$.note'", hashKey)).ShouldBe(1);
    }

    [Fact]
    public async Task A_signed_Slack_form_body_holding_a_published_test_card_number_stores_no_payload()
    {
        var body = $"command=%2Fpay&text=my+card+is+4242+4242+4242+4242&trigger_id={UniqueToken.New()}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(body));

        using var response = await PostSlackFormAsync(body);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await CountAsync("SELECT count(*) FROM inbox_events WHERE body_sha256 = @p", hash)).ShouldBe(0);
        (await CountAsync("SELECT count(*) FROM card_data_rejections WHERE source = 'slack' AND dedup_key = @p AND matched_field_path = '$' AND reason_code = 'card_number'", "sha256:" + Convert.ToHexStringLower(hash))).ShouldBe(1);
    }

    [Fact]
    public async Task A_Slack_form_body_with_no_card_number_is_stored_byte_for_byte()
    {
        var body = $"command=%2Fdeploy&text=build+4711%20to+100%&trigger_id={UniqueToken.New()}";

        using var response = await PostSlackFormAsync(body);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var stored = CapturedFor(Encoding.UTF8.GetBytes(body));
        stored.DataContentType.ShouldBe("application/x-www-form-urlencoded");
        (await PayloadAsync(stored.Id)).ShouldBe(Encoding.UTF8.GetBytes(body));
    }

    [Fact]
    public async Task A_card_number_in_an_excluded_field_is_stored()
    {
        var body = Encoding.UTF8.GetBytes($$$$"""{"id":"evt_{{{{UniqueToken.New()}}}}","type":"charge.succeeded","data":{"object":{"reference":"4242424242424242"}}}""");

        using var response = await PostStripeAsync(body);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await CountAsync("SELECT count(*) FROM inbox_events WHERE body_sha256 = @p", SHA256.HashData(body))).ShouldBe(1);
    }

    [Fact]
    public async Task The_erasure_index_holds_an_HMAC_of_the_subject_key_and_never_the_plain_value()
    {
        var email = $"subject-{UniqueToken.New()}@example.test";
        var body = Encoding.UTF8.GetBytes($$$$"""{"id":"evt_{{{{UniqueToken.New()}}}}","type":"invoice.paid","data":{"object":{"customer_email":"{{{{email}}}}","updated":1765627200}}}""");

        using var response = await PostStripeAsync(body);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var stored = CapturedFor(body);
        var expected = HMACSHA256.HashData(fixture.SubjectKey, Encoding.UTF8.GetBytes(email));
        (await CountAsync("SELECT count(*) FROM subject_keys WHERE inbox_event_id = @p AND key_hmac = @h AND key_version = 1", stored.Id, expected)).ShouldBe(1);
        var plain = Encoding.UTF8.GetBytes(email);
        (await CountAsync("SELECT count(*) FROM subject_keys WHERE position(@p in key_hmac) > 0 OR position(@p in convert_to(tenant_id, 'UTF8')) > 0", plain)).ShouldBe(0);
        stored.Extensions[CloudEventEnvelope.ResourceVersionExtension].ShouldBe("1765627200");
    }

    [Fact]
    public async Task A_GitHub_event_is_typed_by_its_event_header_and_action()
    {
        var body = $$"""{"action":"opened","n":"{{UniqueToken.New()}}"}""";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/github") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Hub-Signature-256", Signing.GitHub(fixture.GitHub.Secret, body));
        request.Headers.Add("X-GitHub-Delivery", Guid.NewGuid().ToString());
        request.Headers.Add("X-GitHub-Event", "pull_request");

        using var response = await fixture.Factory.CreateClient().SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var stored = CapturedFor(Encoding.UTF8.GetBytes(body));
        stored.Type.ShouldBe("github.pull_request.opened");
        stored.Time.ShouldBe(IngestFixture.Now);
    }

    [Fact]
    public async Task The_ingest_trace_context_travels_in_the_traceparent_extension()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Microsoft.AspNetCore",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        var body = Encoding.UTF8.GetBytes($$"""{"id":"evt_{{UniqueToken.New()}}","type":"invoice.paid"}""");

        using var response = await PostStripeAsync(body);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        CapturedFor(body).Extensions[CloudEventEnvelope.TraceParentExtension].ShouldMatch("^00-[0-9a-f]{32}-[0-9a-f]{16}-0[01]$");
    }

    [Fact]
    public async Task A_body_over_the_cap_gets_413_as_Problem_Details()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/spy") { Content = new StringContent(new string('x', IngestFixture.SpyCap + 1)) };

        using var response = await fixture.Factory.CreateClient().SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        problem.RootElement.GetProperty("status").GetInt32().ShouldBe(413);
    }

    [Fact]
    public async Task An_unhandled_failure_is_a_500_Problem_Details_with_no_exception_text()
    {
        await using var failing = fixture.Create(
            new Dictionary<string, string?>
            {
                ["HookR:Sources:github:Scheme"] = "github",
                ["HookR:Sources:github:Secrets:0:Value"] = fixture.GitHub.Secret,
            },
            services => services.AddSingleton<IInboxStore, FailingInboxStore>());
        var body = """{"n":1}""";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/github") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Hub-Signature-256", Signing.GitHub(fixture.GitHub.Secret, body));

        using var response = await failing.CreateClient().SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        var text = await response.Content.ReadAsStringAsync(Ct);
        text.ShouldNotContain(FailingInboxStore.Secret);
        text.ShouldNotContain("InvalidOperationException");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private InboxEvent CapturedFor(byte[] body)
    {
        var hash = SHA256.HashData(body);
        return fixture.Captured.Events.Single(e => e.BodySha256.Span.SequenceEqual(hash));
    }

    private async Task<HttpResponseMessage> PostStripeAsync(byte[] body)
    {
        var timestamp = IngestFixture.Now.ToUnixTimeSeconds();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/stripe") { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Add("Stripe-Signature", Signing.Stripe(fixture.StripeSecret, timestamp, Encoding.UTF8.GetString(body)));
        return await fixture.Factory.CreateClient().SendAsync(request, Ct);
    }

    private async Task<HttpResponseMessage> PostSlackFormAsync(string body)
    {
        var timestamp = IngestFixture.Now.ToUnixTimeSeconds();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/slack") { Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded") };
        request.Headers.Add("X-Slack-Signature", Signing.Slack(fixture.SlackSecret, timestamp, body));
        request.Headers.Add("X-Slack-Request-Timestamp", timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return await fixture.Factory.CreateClient().SendAsync(request, Ct);
    }

    private async Task<byte[]> PayloadAsync(Guid id)
    {
        await using var connection = new NpgsqlConnection(fixture.Database.MigratorConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT payload FROM inbox_events WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", id);
        return (byte[])(await command.ExecuteScalarAsync(Ct))!;
    }

    private async Task<long> CountAsync(string sql, params object[] values)
    {
        await using var connection = new NpgsqlConnection(fixture.Database.MigratorConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        var names = new[] { "p", "h" };
        for (var i = 0; i < values.Length; i++)
        {
            command.Parameters.AddWithValue(names[i], values[i]);
        }

        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private async Task<(string, string?, string, string)> RejectionAsync(string eventId)
    {
        await using var connection = new NpgsqlConnection(fixture.Database.MigratorConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT source, event_id, matched_field_path, reason_code FROM card_data_rejections WHERE event_id = @e", connection);
        command.Parameters.AddWithValue("e", eventId);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        (await reader.ReadAsync(Ct)).ShouldBeTrue();
        return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2), reader.GetString(3));
    }

    /// <summary>Sums one counter on the HookR meter, by source, while it is alive.</summary>
    private sealed class CounterListener : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _totals = new();

        public CounterListener(string instrument)
        {
            _listener.InstrumentPublished = (published, listener) =>
            {
                if (published.Meter.Name == IngestMetrics.MeterName && published.Name == instrument)
                {
                    listener.EnableMeasurementEvents(published);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    if (tag.Key == "hookr.source")
                    {
                        _totals.AddOrUpdate((string)tag.Value!, value, (_, total) => total + value);
                    }
                }
            });
            _listener.Start();
        }

        public long Total(string source) => _totals.GetValueOrDefault(source);

        public void Dispose() => _listener.Dispose();
    }
}
