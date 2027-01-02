using HookR.Core.Delivery;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HookR.Sinks.Aws;

/// <summary>Registers the SQS and SNS sinks (card P-13).</summary>
public static class AwsSinkExtensions
{
    /// <summary>
    /// Adds the sinks and the validators for the destination kinds <c>sqs</c> and <c>sns</c>. Credentials come from the AWS
    /// SDK's default chain, such as the task role, and nothing here asks for them until a message is sent. The role needs
    /// <c>sqs:GetQueueUrl</c> and <c>sqs:SendMessage</c> on each queue, and <c>sns:Publish</c> on each topic.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <returns>The same services.</returns>
    public static IServiceCollection AddHookRAwsSinks(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(service => service.ImplementationType == typeof(SqsSink)))
        {
            return services;
        }

        services.TryAddSingleton<IAwsClients, AwsClients>();
        services.AddSingleton<IDestinationSink, SqsSink>();
        services.AddSingleton<IDestinationSink, SnsSink>();
        services.AddSingleton<IDestinationValidator>(new AwsDestinationValidator(AwsDestination.SqsKind));
        services.AddSingleton<IDestinationValidator>(new AwsDestinationValidator(AwsDestination.SnsKind));
        return services;
    }
}
