using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace HookR.AspNetCore;

/// <summary>
/// The sink for the kind <c>handler</c> (card P-09): calls the <see cref="IWebhookHandler"/> that the destination's
/// <c>name</c> setting names, in a new dependency injection scope for each attempt. A name that no handler in this host
/// has fails with <see cref="DestinationRouter.NoSinkErrorCode"/>, like a kind that no sink serves.
/// </summary>
public sealed class HandlerSink(IServiceScopeFactory scopeFactory) : IDestinationSink
{
    /// <summary>The destination kind, as stored on a subscription.</summary>
    public const string DestinationKind = "handler";

    internal const string NameSetting = "name";

    /// <inheritdoc />
    public string Kind => DestinationKind;

    /// <inheritdoc />
    public async Task<DeliveryAttemptResult> SendAsync(DestinationMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (NameOf(message.Destination.Settings) is not { } name)
        {
            return DeliveryAttemptResult.Failure(DestinationRouter.NoSinkErrorCode);
        }

        var scope = scopeFactory.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            if (scope.ServiceProvider.GetKeyedService<IWebhookHandler>(name) is not { } handler)
            {
                return DeliveryAttemptResult.Failure(DestinationRouter.NoSinkErrorCode);
            }

            await handler.HandleAsync(message, cancellationToken).ConfigureAwait(false);
            return DeliveryAttemptResult.Success;
        }
    }

    /// <summary>The handler a destination names; null when its settings name none.</summary>
    internal static string? NameOf(JsonElement settings) =>
        settings.ValueKind == JsonValueKind.Object
        && settings.TryGetProperty(NameSetting, out var name)
        && name.ValueKind == JsonValueKind.String
            ? name.GetString()
            : null;
}

/// <summary>
/// Checks a subscription to a <c>handler</c> destination before it is saved (card P-15b): its one setting names a handler
/// that <see cref="HookRHandlerExtensions.AddHookRHandler{THandler}"/> registered in this host, by exact case.
/// </summary>
internal sealed class HandlerDestinationValidator(IServiceProviderIsKeyedService handlers) : IDestinationValidator
{
    private const string MaskText = "***";

    /// <inheritdoc />
    public string Kind => HandlerSink.DestinationKind;

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ValidateAsync(Subscription subscription, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        IReadOnlyList<string> problems = Problem(subscription.Destination.Settings) is { } problem ? [problem] : [];
        return Task.FromResult(problems);
    }

    /// <summary>
    /// The destination as it is: the name of a handler opens nothing. Settings that are not valid show nothing, since any
    /// part of them may be a secret someone put in the wrong place.
    /// </summary>
    /// <param name="destination">A destination of this kind.</param>
    public SubscriptionDestination Mask(SubscriptionDestination destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return Problem(destination.Settings) is null
            ? destination
            : destination with { Settings = JsonSerializer.SerializeToElement(new Dictionary<string, string> { [HandlerSink.NameSetting] = MaskText }) };
    }

    /// <summary>The handler's name, after <c>handler:</c>, so that no name can look like another kind's key.</summary>
    /// <param name="destination">A destination of this kind.</param>
    public string? KeyFor(SubscriptionDestination destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return Problem(destination.Settings) is null ? $"{Kind}:{HandlerSink.NameOf(destination.Settings)}" : null;
    }

    private string? Problem(JsonElement settings)
    {
        if (HandlerSink.NameOf(settings) is not { } name)
        {
            return "name is required, as text.";
        }

        if (settings.EnumerateObject().Any(setting => setting.Name != HandlerSink.NameSetting))
        {
            return "name is the only setting a handler destination has.";
        }

        return handlers.IsKeyedService(typeof(IWebhookHandler), name) ? null : "name is not a handler that this host's code registers.";
    }
}
