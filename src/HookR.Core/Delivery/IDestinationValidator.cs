using HookR.Core.Routing;

namespace HookR.Core.Delivery;

/// <summary>
/// Checks a subscription against the rules of one destination kind before it is saved (ADR 0008, decision 4). Kept apart
/// from <see cref="IDestinationSink"/>, so the admin API can check a destination without being able to send to it.
/// </summary>
public interface IDestinationValidator
{
    /// <summary>The kind it checks, for example <c>http</c>. Each kind has exactly one validator.</summary>
    string Kind { get; }

    /// <summary>
    /// Every problem with the subscription's destination; empty when valid. A message names the setting and never repeats
    /// its value. It makes no network call.
    /// </summary>
    /// <param name="subscription">
    /// The whole subscription, not only its destination, because a kind can have a rule about more than its own settings.
    /// </param>
    IReadOnlyList<string> Validate(Subscription subscription);
}
