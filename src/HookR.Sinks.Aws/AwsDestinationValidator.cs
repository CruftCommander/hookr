using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Routing;

namespace HookR.Sinks.Aws;

/// <summary>Checks a subscription to an <c>sqs</c> or <c>sns</c> destination before it is saved (card P-13). It never calls AWS.</summary>
internal sealed class AwsDestinationValidator(string kind) : IDestinationValidator
{
    private const string MaskText = "***";

    /// <inheritdoc />
    public string Kind => kind;

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ValidateAsync(Subscription subscription, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        IReadOnlyList<string> problems = AwsDestination.Read(kind, subscription.Destination.Settings, out _) is { } problem ? [problem] : [];
        return Task.FromResult(problems);
    }

    /// <summary>
    /// The destination as it is: an ARN and a message group name things, and neither opens anything. Settings that are not
    /// valid show nothing, since any part of them may be a secret someone put in the wrong place.
    /// </summary>
    /// <param name="destination">A destination of this kind.</param>
    public SubscriptionDestination Mask(SubscriptionDestination destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return AwsDestination.Read(kind, destination.Settings, out _) is null
            ? destination
            : new SubscriptionDestination(destination.Kind, JsonSerializer.SerializeToElement(new Dictionary<string, string> { [AwsDestination.ArnSetting] = MaskText }));
    }

    /// <summary>The ARN. Two message groups of one queue share a key, because they share the queue.</summary>
    /// <param name="destination">A destination of this kind.</param>
    public string? KeyFor(SubscriptionDestination destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return AwsDestination.Read(kind, destination.Settings, out var aws) is null ? aws!.Arn : null;
    }
}
