using System.Diagnostics.Metrics;

namespace HookR.AspNetCore;

/// <summary>HookR's ingest metrics, on the <c>HookR</c> meter (plan, Observability).</summary>
internal sealed class IngestMetrics
{
    /// <summary>The meter name an OpenTelemetry exporter subscribes to.</summary>
    public const string MeterName = "HookR";

    private readonly Counter<long> _cardDataRejections;

    public IngestMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _cardDataRejections = meter.CreateCounter<long>(
            "hookr.card_data_rejections",
            unit: "{request}",
            description: "Webhooks refused because the body holds a card number; an alarm watches it.");
    }

    public void CardDataRejected(string source) =>
        _cardDataRejections.Add(1, new KeyValuePair<string, object?>("hookr.source", source));
}
