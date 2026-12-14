using HookR.Core.Dedup;
using HookR.Core.Envelope;
using HookR.Core.Erasure;
using HookR.Core.Verification;
using Microsoft.Extensions.Options;

namespace HookR.AspNetCore;

/// <summary>
/// A configured source, ready for the request path: its verifier and parsed secrets, how it reads dedup keys and event
/// metadata, and the paths it reads subject keys and the resource version from.
/// </summary>
internal sealed record Source(
    string Name,
    SourceOptions Options,
    IWebhookVerifier Verifier,
    IReadOnlyList<SigningSecret> Secrets,
    IDedupKeyExtractor DedupKeys,
    IEventMetadataReader Metadata,
    JsonFieldPath? ResourceVersionPath,
    IReadOnlyList<JsonFieldPath> SubjectKeyPaths,
    IReadOnlySet<string> CardDetectionExcludedPaths);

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
        SubjectKeyHasher = SubjectKeyConfiguration.CreateHasher(options.Value.SubjectKeys);
        _sources = options.Value.Sources.ToDictionary(
            entry => entry.Key,
            entry =>
            {
                var source = entry.Value;
                var provider = byScheme[source.Scheme];
                return new Source(
                    entry.Key,
                    source,
                    provider.Create(source, timeProvider),
                    [.. source.Secrets.Select(provider.ToSecret)],
                    provider.CreateDedupKeyExtractor(source),
                    provider.CreateEventMetadataReader(source),
                    source.ResourceVersionJsonPath is null ? null : JsonFieldPath.Parse(source.ResourceVersionJsonPath),
                    [.. source.SubjectKeyPaths.Select(JsonFieldPath.Parse)],
                    new HashSet<string>(source.CardDetectionExcludedPaths, StringComparer.Ordinal));
            },
            StringComparer.Ordinal);
    }

    /// <summary>Hashes subject keys for the erasure index; null when no keys are configured, which means no source uses them.</summary>
    public SubjectKeyHasher? SubjectKeyHasher { get; }

    public bool TryGet(string name, out Source source) => _sources.TryGetValue(name, out source!);
}
