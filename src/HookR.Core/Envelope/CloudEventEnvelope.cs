using System.Text.Json;
using HookR.Core.Storage;

namespace HookR.Core.Envelope;

/// <summary>
/// HookR's CloudEvents 1.0 envelope (plan, Canonical envelope). HookR owns this type rather than taking a CloudEvents
/// SDK dependency (Jeff's decision, December 13, 2026); a test checks it against <c>CloudNative.CloudEvents</c>. The
/// payload is carried byte for byte and never transformed.
/// </summary>
/// <param name="Id">HookR's id for the event, a version 7 GUID.</param>
/// <param name="SourceName">The configured source name; the CloudEvents <c>source</c> is <c>/hooks/{source}</c>.</param>
/// <param name="Type">The CloudEvents <c>type</c>: <c>{source}.{provider event type}</c>.</param>
/// <param name="Time">The provider's event time, or when HookR received the event.</param>
/// <param name="DataContentType">The request's media type.</param>
/// <param name="Subject">The CloudEvents <c>subject</c>, when known.</param>
/// <param name="Extensions">Extension attributes, such as <c>traceparent</c> and <c>resourceversion</c>.</param>
/// <param name="Data">The raw payload.</param>
public sealed record CloudEventEnvelope(
    Guid Id,
    string SourceName,
    string Type,
    DateTimeOffset Time,
    string DataContentType,
    string? Subject,
    IReadOnlyDictionary<string, string> Extensions,
    ReadOnlyMemory<byte> Data)
{
    /// <summary>The CloudEvents version HookR writes.</summary>
    public const string SpecVersion = "1.0";

    /// <summary>
    /// The envelope schema version written on every inbox row (plan, Envelope versioning). Raise it when the mapping
    /// from a request to an envelope changes, so an old row still replays as it was stored.
    /// </summary>
    public const int SchemaVersion = 1;

    /// <summary>The <c>traceparent</c> extension: the W3C trace context of the ingest request.</summary>
    public const string TraceParentExtension = "traceparent";

    /// <summary>The <c>resourceversion</c> extension: the provider's resource version or updated-at, when configured.</summary>
    public const string ResourceVersionExtension = "resourceversion";

    /// <summary>The CloudEvents <c>source</c> attribute, a URI reference.</summary>
    public string Source => "/hooks/" + SourceName;

    /// <summary>Rebuilds the envelope a stored event was written with.</summary>
    /// <param name="inboxEvent">The stored event.</param>
    public static CloudEventEnvelope From(InboxEvent inboxEvent)
    {
        ArgumentNullException.ThrowIfNull(inboxEvent);
        return new CloudEventEnvelope(
            inboxEvent.Id,
            inboxEvent.Source,
            inboxEvent.Type,
            inboxEvent.Time,
            inboxEvent.DataContentType,
            inboxEvent.Subject,
            inboxEvent.Extensions,
            inboxEvent.Payload);
    }

    /// <summary>
    /// Writes the envelope in the CloudEvents JSON event format (structured mode). A JSON payload is written as
    /// <c>data</c> exactly as received; any other payload as <c>data_base64</c>, so its bytes survive.
    /// </summary>
    public byte[] ToJson()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("specversion", SpecVersion);
            writer.WriteString("id", Id.ToString());
            writer.WriteString("source", Source);
            writer.WriteString("type", Type);
            writer.WriteString("time", Time.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", System.Globalization.CultureInfo.InvariantCulture));
            writer.WriteString("datacontenttype", DataContentType);
            if (Subject is not null)
            {
                writer.WriteString("subject", Subject);
            }

            foreach (var (name, value) in Extensions.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                writer.WriteString(name, value);
            }

            if (IsJsonMediaType(DataContentType) && IsJson(Data))
            {
                writer.WritePropertyName("data");
                writer.WriteRawValue(Data.Span, skipInputValidation: true);
            }
            else
            {
                writer.WriteBase64String("data_base64", Data.Span);
            }

            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private static bool IsJsonMediaType(string mediaType) =>
        mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
        || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase);

    // A byte order mark would be copied into the middle of the envelope, so such a body goes out as base64.
    private static bool IsJson(ReadOnlyMemory<byte> data)
    {
        if (data.Span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(data);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
