using HookR.Core.Routing;

namespace HookR.Core.Delivery;

/// <summary>
/// What the admin API needs from one destination kind (ADR 0008, decision 4): checking a subscription before it is saved,
/// and hiding what its settings may not show. Kept apart from <see cref="IDestinationSink"/>, so the admin API can check a
/// destination without being able to send to it.
/// </summary>
public interface IDestinationValidator
{
    /// <summary>The kind it checks, for example <c>http</c>. Each kind has exactly one validator.</summary>
    string Kind { get; }

    /// <summary>
    /// Every problem with the subscription's destination; empty when valid. A message names the setting and never repeats
    /// its value or an address it resolved to. It may look up a host name, for an early SSRF check, but it never contacts
    /// the destination. Passing is not a promise: the sink checks again on every attempt.
    /// </summary>
    /// <param name="subscription">
    /// The whole subscription, not only its destination, because a kind can have a rule about more than its own settings.
    /// </param>
    /// <param name="cancellationToken">Cancels the check.</param>
    Task<IReadOnlyList<string>> ValidateAsync(Subscription subscription, CancellationToken cancellationToken);

    /// <summary>
    /// The destination as the admin API may show it, with every part of the settings that can carry a secret replaced,
    /// such as a URL's path and query.
    /// </summary>
    /// <param name="destination">A destination of this kind.</param>
    SubscriptionDestination Mask(SubscriptionDestination destination);

    /// <summary>
    /// What identifies the destination (card P-16): the same text for two subscriptions that send to one place, whatever
    /// else their settings say. It never holds a part that can carry a token, such as a URL's query. Two kinds never give
    /// the same key.
    /// </summary>
    /// <param name="destination">A destination of this kind.</param>
    /// <returns>The key; null when the settings are not valid.</returns>
    string? KeyFor(SubscriptionDestination destination);
}
