using HookR.Core.Delivery;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace HookR.Sinks.Http;

/// <summary>Registers the HTTP sink (cards P-11 and P-12).</summary>
public static class HttpSinkExtensions
{
    /// <summary>
    /// Adds the sink and the validator for the destination kind <c>http</c>, with the address check on every connection.
    /// The host must bind the returned options to <c>HookR:Http</c>, name its database with
    /// <see cref="HttpDestinationOptions.ProtectDatabase"/>, and register an <see cref="IOutboundSecretProvider"/> and a
    /// <see cref="TimeProvider"/>.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <returns>The options, to configure.</returns>
    public static OptionsBuilder<HttpDestinationOptions> AddHookRHttpSink(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IHostAddresses, SystemHostAddresses>();
        services.TryAddSingleton<IAddressDialer, TcpDialer>();
        services.TryAddSingleton<DestinationConnector>();
        services.TryAddSingleton<ServerTrust>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<HttpDestinationOptions>, HttpDestinationOptionsValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDestinationValidator, HttpDestinationValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDestinationSink, HttpSink>());
        return services.AddOptions<HttpDestinationOptions>().ValidateOnStart();
    }
}
