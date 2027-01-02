using HookR.Core.Delivery;
using HookR.Verifiers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace HookR.AspNetCore;

/// <summary>
/// <see cref="IOutboundSecretProvider"/> on HookR's own configuration (card P-10): the reference
/// <c>config:orders-2027</c> is the value of <c>HookR:OutboundSecrets:orders-2027</c>. The values are read once, so adding
/// or changing one needs a restart.
/// </summary>
internal sealed class ConfigurationOutboundSecretProvider : IOutboundSecretProvider
{
    /// <summary>What a reference to a configured secret starts with, so another kind of store can have its own.</summary>
    public const string ReferencePrefix = "config:";

    private static readonly ValueTask<IReadOnlyList<ReadOnlyMemory<byte>>?> Unavailable = new((IReadOnlyList<ReadOnlyMemory<byte>>?)null);

    private readonly Dictionary<string, ReadOnlyMemory<byte>> _keys;

    /// <summary>Reads every configured secret. The options are already valid (startup validation).</summary>
    /// <param name="options">The secrets by name.</param>
    public ConfigurationOutboundSecretProvider(IOptions<OutboundSecretOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _keys = options.Value.Values.ToDictionary(
            secret => ReferencePrefix + secret.Key,
            secret => (ReadOnlyMemory<byte>)StandardWebhooksSecret.Parse(secret.Value!),
            StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ReadOnlyMemory<byte>>?> ResolveAsync(IReadOnlyList<string> references, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(references);
        if (references.Count is 0 or > IOutboundSecretProvider.MaximumReferences)
        {
            return Unavailable;
        }

        var keys = new ReadOnlyMemory<byte>[references.Count];
        for (var i = 0; i < keys.Length; i++)
        {
            if (!_keys.TryGetValue(references[i], out keys[i]))
            {
                return Unavailable;
            }
        }

        return new ValueTask<IReadOnlyList<ReadOnlyMemory<byte>>?>(keys);
    }
}

/// <summary>Registers the outbound signing secrets (card P-10).</summary>
public static class HookROutboundSecretExtensions
{
    /// <summary>
    /// Adds an <see cref="IOutboundSecretProvider"/> that reads <c>HookR:OutboundSecrets</c>, validated at startup, so a
    /// malformed or too short secret fails the deploy.
    /// </summary>
    public static IServiceCollection AddHookROutboundSecrets(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // Read by hand, because the binder leaves out a name whose value is missing or is a section, and startup must fail for it.
        services.AddOptions<OutboundSecretOptions>()
            .Configure(options =>
            {
                foreach (var secret in configuration.GetSection(OutboundSecretOptions.SectionName).GetChildren())
                {
                    options.Values[secret.Key] = secret.Value;
                }
            })
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<OutboundSecretOptions>, OutboundSecretOptionsValidator>());
        services.TryAddSingleton<IOutboundSecretProvider, ConfigurationOutboundSecretProvider>();
        return services;
    }
}
