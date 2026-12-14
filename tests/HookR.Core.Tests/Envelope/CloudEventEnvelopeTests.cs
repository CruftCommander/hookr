using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HookR.Core.Envelope;
using HookR.Core.Storage;
using Shouldly;

namespace HookR.Core.Tests.Envelope;

public sealed class CloudEventEnvelopeTests
{
    private static readonly DateTimeOffset Time = new(2026, 12, 13, 12, 0, 0, 250, TimeSpan.Zero);
    private static readonly Guid Id = Guid.Parse("019b1756-6c00-7000-8000-000000000001");

    [Fact]
    public void A_JSON_payload_is_written_as_data_exactly_as_received()
    {
        var json = Parse(Envelope("application/json", """{"b":2,  "a":[1,2]}""", subject: "cus_1").ToJson());

        json.GetProperty("specversion").GetString().ShouldBe("1.0");
        json.GetProperty("id").GetString().ShouldBe(Id.ToString());
        json.GetProperty("source").GetString().ShouldBe("/hooks/billing");
        json.GetProperty("type").GetString().ShouldBe("billing.invoice.paid");
        json.GetProperty("time").GetString().ShouldBe("2026-12-13T12:00:00.25Z");
        json.GetProperty("datacontenttype").GetString().ShouldBe("application/json");
        json.GetProperty("subject").GetString().ShouldBe("cus_1");
        json.GetProperty("traceparent").GetString().ShouldBe("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01");
        json.GetProperty("data").GetRawText().ShouldBe("""{"b":2,  "a":[1,2]}""");
        json.TryGetProperty("data_base64", out _).ShouldBeFalse();
    }

    [Fact]
    public void A_structured_JSON_media_type_also_writes_data() =>
        Parse(Envelope("application/vnd.api+json", """{"a":1}""").ToJson()).TryGetProperty("data", out _).ShouldBeTrue();

    [Theory]
    [InlineData("application/octet-stream", "plain bytes")]
    [InlineData("application/x-www-form-urlencoded", "token=x&text=hi")]
    [InlineData("application/json", "{\"truncated\":")]
    public void Any_other_payload_is_written_as_data_base64(string mediaType, string body)
    {
        var json = Parse(Envelope(mediaType, body).ToJson());

        json.GetProperty("data_base64").GetBytesFromBase64().ShouldBe(Encoding.UTF8.GetBytes(body));
        json.TryGetProperty("data", out _).ShouldBeFalse();
        json.TryGetProperty("subject", out _).ShouldBeFalse();
    }

    [Fact]
    public void A_JSON_payload_with_a_byte_order_mark_is_written_as_base64_so_the_envelope_stays_valid()
    {
        byte[] body = [0xEF, 0xBB, 0xBF, .. "{\"a\":1}"u8];
        var envelope = new CloudEventEnvelope(Id, "billing", "billing.x", Time, "application/json", null, new Dictionary<string, string>(), body);

        Parse(envelope.ToJson()).GetProperty("data_base64").GetBytesFromBase64().ShouldBe(body);
    }

    [Fact]
    public void From_rebuilds_the_envelope_a_stored_event_was_written_with()
    {
        byte[] payload = "{}"u8.ToArray();
        var extensions = new Dictionary<string, string> { ["traceparent"] = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" };
        var stored = new InboxEvent(Id, "billing", "evt_1", SHA256.HashData(payload), Time, 1, "billing.invoice.paid", "cus_1", Time, "application/json", extensions, payload);

        var envelope = CloudEventEnvelope.From(stored);

        envelope.ShouldBe(new CloudEventEnvelope(Id, "billing", "billing.invoice.paid", Time, "application/json", "cus_1", extensions, stored.Payload));
        Should.Throw<ArgumentNullException>(() => CloudEventEnvelope.From(null!));
    }

    private static CloudEventEnvelope Envelope(string mediaType, string body, string? subject = null) =>
        new(Id, "billing", "billing.invoice.paid", Time, mediaType, subject,
            new Dictionary<string, string> { ["traceparent"] = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" },
            Encoding.UTF8.GetBytes(body));

    private static JsonElement Parse(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
