using System.Collections.Concurrent;
using Amazon;
using Amazon.Runtime;
using Amazon.SimpleNotificationService;
using Amazon.SQS;

namespace HookR.Sinks.Aws;

/// <summary>One client for each service and region. A port, so tests need no AWS account.</summary>
internal interface IAwsClients
{
    IAmazonSQS Sqs(RegionEndpoint region);

    IAmazonSimpleNotificationService Sns(RegionEndpoint region);
}

/// <summary>
/// The SDK's own clients. No credential is passed in, so the SDK finds them where the host runs: the task or instance
/// role, or the environment. A client is safe to share and keeps its connections, so each is kept.
/// </summary>
internal sealed class AwsClients : IAwsClients, IDisposable
{
    private readonly ConcurrentDictionary<RegionEndpoint, IAmazonSQS> _sqs = new();
    private readonly ConcurrentDictionary<RegionEndpoint, IAmazonSimpleNotificationService> _sns = new();

    public IAmazonSQS Sqs(RegionEndpoint region) =>
        _sqs.GetOrAdd(region, static r => new AmazonSQSClient(OneAttempt(new AmazonSQSConfig { RegionEndpoint = r })));

    public IAmazonSimpleNotificationService Sns(RegionEndpoint region) =>
        _sns.GetOrAdd(region, static r => new AmazonSimpleNotificationServiceClient(OneAttempt(new AmazonSimpleNotificationServiceConfig { RegionEndpoint = r })));

    public void Dispose()
    {
        foreach (var client in _sqs.Values)
        {
            client.Dispose();
        }

        foreach (var client in _sns.Values)
        {
            client.Dispose();
        }
    }

    /// <summary>No retry inside the SDK: every attempt is counted on the outbox row, and the dispatcher retries.</summary>
    /// <typeparam name="T">The service's configuration.</typeparam>
    /// <param name="config">The configuration to change and return.</param>
    internal static T OneAttempt<T>(T config)
        where T : ClientConfig
    {
        config.MaxErrorRetry = 0;
        return config;
    }
}
