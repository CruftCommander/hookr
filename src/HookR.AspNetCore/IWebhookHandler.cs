using HookR.Core.Delivery;
using Microsoft.Extensions.DependencyInjection;

namespace HookR.AspNetCore;

/// <summary>
/// Code in the host that receives events from subscriptions whose destination kind is <c>handler</c> (ADR 0008,
/// decision 4). Register it with <see cref="HookRHandlerExtensions.AddHookRHandler{THandler}"/>.
/// </summary>
public interface IWebhookHandler
{
    /// <summary>
    /// Handles one attempt. Returning means the event was handled. Throwing is a failed attempt: the delivery records
    /// only the code <c>sink_error</c>, never the exception, so log here what an operator needs. Delivery is at least
    /// once, so an event can arrive again with the same idempotency key.
    /// </summary>
    /// <param name="message">The event, its idempotency key, and which attempt this is.</param>
    /// <param name="cancellationToken">Fires when the attempt times out or the host stops; stop promptly.</param>
    Task HandleAsync(DestinationMessage message, CancellationToken cancellationToken);
}

/// <summary>Registers in-process handlers (card P-09).</summary>
public static class HookRHandlerExtensions
{
    /// <summary>
    /// Registers <typeparamref name="THandler"/> under <paramref name="name"/>. A subscription reaches it with the
    /// destination kind <c>handler</c> and the setting <c>name</c>. Each attempt creates the handler in a new scope, so
    /// it can use scoped services.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="name">The name subscriptions use, matched by exact case.</param>
    /// <exception cref="ArgumentException">The name is empty, or another handler already has it.</exception>
    public static IServiceCollection AddHookRHandler<THandler>(this IServiceCollection services, string name)
        where THandler : class, IWebhookHandler
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (services.Any(service => service.IsKeyedService && service.ServiceType == typeof(IWebhookHandler) && name.Equals(service.ServiceKey)))
        {
            throw new ArgumentException($"A handler named '{name}' is already registered.", nameof(name));
        }

        return services.AddKeyedScoped<IWebhookHandler, THandler>(name);
    }
}
