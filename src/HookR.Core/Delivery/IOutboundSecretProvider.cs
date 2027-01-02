namespace HookR.Core.Delivery;

/// <summary>
/// Turns the secret names a subscription holds into signing keys (ADR 0008, decision 6). The database keeps only the
/// names, such as <c>config:orders-2027</c>; a value never goes back into it, into an API response, or into a log.
/// </summary>
public interface IOutboundSecretProvider
{
    /// <summary>
    /// The code a sink records when <see cref="ResolveAsync"/> returns null. The sink fails the attempt with it and sends
    /// nothing: HookR never sends unsigned because a secret is missing.
    /// </summary>
    const string UnavailableErrorCode = "secret_unavailable";

    /// <summary>The most names one subscription may hold: the current secret and the one it is moving to or from.</summary>
    const int MaximumReferences = 2;

    /// <summary>Resolves every name, or none.</summary>
    /// <param name="references">One name, or two while a secret is being replaced; the request is signed with each.</param>
    /// <param name="cancellationToken">Fires when the attempt times out or the dispatcher stops.</param>
    /// <returns>
    /// The keys, in the order of <paramref name="references"/>; or null when any name can't be resolved, when there is no
    /// name, or when there are more than <see cref="MaximumReferences"/>. Never a shorter list.
    /// </returns>
    ValueTask<IReadOnlyList<ReadOnlyMemory<byte>>?> ResolveAsync(IReadOnlyList<string> references, CancellationToken cancellationToken);
}
