namespace HookR.Core.Delivery;

/// <summary>
/// Finds the sink for a destination kind (ADR 0008, decision 4). Kept apart from <see cref="DestinationRouter"/>, because
/// a test send uses the same lookup without a claimed row.
/// </summary>
public sealed class DestinationSinkCatalog
{
    private readonly Dictionary<string, IDestinationSink> _sinks = new(StringComparer.Ordinal);

    /// <summary>Creates a catalog of every registered sink.</summary>
    /// <param name="sinks">One sink for each kind.</param>
    /// <exception cref="ArgumentException">Two sinks serve the same kind, so which one would send is unclear.</exception>
    public DestinationSinkCatalog(IEnumerable<IDestinationSink> sinks)
    {
        ArgumentNullException.ThrowIfNull(sinks);
        foreach (var sink in sinks)
        {
            if (!_sinks.TryAdd(sink.Kind, sink))
            {
                throw new ArgumentException($"More than one sink serves the destination kind '{sink.Kind}'.", nameof(sinks));
            }
        }
    }

    /// <summary>The sink that serves <paramref name="kind"/>, by exact case; null when none does.</summary>
    /// <param name="kind">A destination's kind, for example <c>http</c>.</param>
    public IDestinationSink? Find(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);
        return _sinks.GetValueOrDefault(kind);
    }
}
