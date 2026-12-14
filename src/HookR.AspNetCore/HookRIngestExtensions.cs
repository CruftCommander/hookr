using HookR.Verifiers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HookR.AspNetCore;

/// <summary>Registers and maps HookR's ingest endpoint.</summary>
public static class HookRIngestExtensions
{
    /// <summary>
    /// Adds the ingest services and binds <see cref="HookROptions"/> from the <c>HookR</c> section, validated at
    /// startup, and RFC 9457 Problem Details for errors. The host must also register an
    /// <see cref="Core.Storage.IInboxStore"/> and an <see cref="Core.Storage.ICardDataRejectionStore"/>, and should call
    /// <c>UseExceptionHandler()</c> so an unhandled error is Problem Details too.
    /// </summary>
    public static IServiceCollection AddHookRIngest(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton(TimeProvider.System);
        services.AddOptions<HookROptions>().Bind(configuration.GetSection(HookROptions.SectionName)).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<HookROptions>, SourceOptionsValidator>());
        services.TryAddEnumerable(
        [
            ServiceDescriptor.Singleton<VerifierProvider, GitHubVerifierProvider>(),
            ServiceDescriptor.Singleton<VerifierProvider, ShopifyVerifierProvider>(),
            ServiceDescriptor.Singleton<VerifierProvider, StripeVerifierProvider>(),
            ServiceDescriptor.Singleton<VerifierProvider, SlackVerifierProvider>(),
            ServiceDescriptor.Singleton<VerifierProvider, StandardWebhooksVerifierProvider>(),
            ServiceDescriptor.Singleton<VerifierProvider, GenericHmacVerifierProvider>(),
        ]);
        services.AddProblemDetails();
        services.AddMetrics();
        services.TryAddSingleton<IngestMetrics>();
        services.TryAddSingleton<SourceRegistry>();
        services.TryAddScoped<IngestEndpoint>();
        services.AddHostedService<ReplayProtectionWarning>();
        return services;
    }

    /// <summary>Maps <c>POST /hooks/{source}</c>.</summary>
    public static IEndpointConventionBuilder MapWebhooks(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost("/hooks/{source}", (HttpContext context, string source, IngestEndpoint endpoint) => endpoint.HandleAsync(context, source));
}

/// <summary>Logs one warning per source that turned replay protection off.</summary>
internal sealed class ReplayProtectionWarning(IOptions<HookROptions> options, ILogger<ReplayProtectionWarning> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var (name, source) in options.Value.Sources)
        {
            if (source.Scheme == "generic-hmac" && source.GenericHmac.ReplayProtection == ReplayProtection.None)
            {
                IngestLog.NoReplayProtection(logger, name);
            }
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
