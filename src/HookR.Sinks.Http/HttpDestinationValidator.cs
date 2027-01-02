using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Routing;

namespace HookR.Sinks.Http;

/// <summary>Checks a subscription to an <c>http</c> destination before it is saved, and masks its URL (card P-11).</summary>
internal sealed class HttpDestinationValidator : IDestinationValidator
{
    /// <inheritdoc />
    public string Kind => HttpDestination.Kind;

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ValidateAsync(Subscription subscription, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        var problems = new List<string>();
        if (HttpDestination.Read(subscription.Destination.Settings, out _) is { } problem)
        {
            problems.Add(problem);
        }

        if (subscription.SigningSecretRefs.Count == 0)
        {
            problems.Add("An http destination needs at least one signing secret. HookR sends nothing unsigned.");
        }
        else if (SigningSecretReference.Problem(subscription.SigningSecretRefs) is { } secretProblem)
        {
            problems.Add(secretProblem);
        }

        return Task.FromResult<IReadOnlyList<string>>(problems);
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
}
