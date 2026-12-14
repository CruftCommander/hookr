using HookR.Core.Dedup;
using HookR.Core.Verification;
using Microsoft.Extensions.Options;

namespace HookR.AspNetCore;

/// <summary>A configured source, ready to verify: its verifier, its parsed secrets, and its dedup key extractor.</summary>
internal sealed record Source(
    string Name,
    SourceOptions Options,
    IWebhookVerifier Verifier,
    IReadOnlyList<SigningSecret> Secrets,
    IDedupKeyExtractor DedupKeys);

/// <summary>
/// The configured sources, built once from validated options. <see cref="SourceOptionsValidator"/> has already run, so
/// building a verifier here cannot fail on configuration.
/// </summary>
internal sealed class SourceRegistry
{
    private readonly Dictionary<string, Source> _sources;

    public SourceRegistry(IOptions<HookROptions> options, IEnumerable<VerifierProvider> providers, TimeProvider timeProvider)
    {
        var byScheme = providers.ToDictionary(p => p.Scheme, StringComparer.Ordinal);
        _sources = options.Value.Sources.ToDictionary(
            entry => entry.Key,
            entry =>
            {
                var provider = byScheme[entry.Value.Scheme];
                return new Source(
                    entry.Key,
                    entry.Value,
                    provider.Create(entry.Value, timeProvider),
                    [.. entry.Value.Secrets.Select(provider.ToSecret)],
                    provider.CreateDedupKeyExtractor(entry.Value));
            },
            StringComparer.Ordinal);
    }

    public bool TryGet(string name, out Source source) => _sources.TryGetValue(name, out source!);
}
