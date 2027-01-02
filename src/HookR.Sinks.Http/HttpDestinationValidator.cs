using System.Net.Sockets;
using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Routing;

namespace HookR.Sinks.Http;

/// <summary>
/// Checks a subscription to an <c>http</c> destination before it is saved, and masks its URL (cards P-11 and P-12). Its
/// address check is an early error only: the one that protects runs on every connection.
/// </summary>
internal sealed class HttpDestinationValidator(DestinationConnector connector) : IDestinationValidator
{
    /// <inheritdoc />
    public string Kind => HttpDestination.Kind;

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ValidateAsync(Subscription subscription, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        var problems = new List<string>();
        if (HttpDestination.Read(subscription.Destination.Settings, out var url) is { } problem)
        {
            problems.Add(problem);
        }
        else if (await AddressProblemAsync(url!, cancellationToken).ConfigureAwait(false) is { } addressProblem)
        {
            problems.Add(addressProblem);
        }

        if (subscription.SigningSecretRefs.Count == 0)
        {
            problems.Add("An http destination needs at least one signing secret. HookR sends nothing unsigned.");
        }
        else if (SigningSecretReference.Problem(subscription.SigningSecretRefs) is { } secretProblem)
        {
            problems.Add(secretProblem);
        }

        return problems;
    }

    /// <inheritdoc />
    public SubscriptionDestination Mask(SubscriptionDestination destination)
    {
        ArgumentNullException.ThrowIfNull(destination);

        // Only the host and port show. Settings that are not valid show nothing, since any part of them may be a secret.
        var masked = HttpDestination.Read(destination.Settings, out var url) is null
            ? $"{url!.GetLeftPart(UriPartial.Authority)}/{HttpDestination.MaskText}"
            : HttpDestination.MaskText;
        return new SubscriptionDestination(destination.Kind, JsonSerializer.SerializeToElement(new Dictionary<string, string> { [HttpDestination.UrlSetting] = masked }));
    }

    /// <summary>
    /// The scheme, the host, the port when it isn't 443, and the path. The query is left out, because it can hold a token.
    /// </summary>
    /// <param name="destination">A destination of this kind.</param>
    public string? KeyFor(SubscriptionDestination destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return HttpDestination.Read(destination.Settings, out var url) is null
            ? new UriBuilder(url!.Scheme, url.IdnHost, url.IsDefaultPort ? -1 : url.Port, url.AbsolutePath).Uri.AbsoluteUri
            : null;
    }

    // Neither message says what the name resolved to, which would let a caller map the network.
    private async Task<string?> AddressProblemAsync(Uri url, CancellationToken cancellationToken)
    {
        try
        {
            return await connector.ResolveAllowedAsync(url.IdnHost, url.Port, cancellationToken).ConfigureAwait(false) is null
                ? "url leads to an address that HookR may not deliver to. An internal service must be listed in the deployment's configuration."
                : null;
        }
        catch (SocketException)
        {
            return "url has a host that could not be looked up.";
        }
    }
}
