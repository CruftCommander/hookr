using System.Text.Json;
using HookR.Core.Delivery;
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

    private const string NameSetting = "name";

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

    private static string? NameOf(JsonElement settings) =>
        settings.ValueKind == JsonValueKind.Object
        && settings.TryGetProperty(NameSetting, out var name)
        && name.ValueKind == JsonValueKind.String
            ? name.GetString()
            : null;
}
