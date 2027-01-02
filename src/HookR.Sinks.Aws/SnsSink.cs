using Amazon.SimpleNotificationService.Model;

namespace HookR.Sinks.Aws;

/// <summary>Publishes one message to a standard SNS topic (card P-13).</summary>
internal sealed class SnsSink(IAwsClients clients) : AwsSink(AwsDestination.SnsKind)
{
    protected override Task SendAsync(AwsDestination destination, string body, string idempotencyKey, CancellationToken cancellationToken) =>
        clients.Sns(destination.Region).PublishAsync(
            new PublishRequest
            {
                TopicArn = destination.Arn,
                Message = body,
                MessageAttributes = new() { [KeyAttribute] = new() { DataType = TextType, StringValue = idempotencyKey } },
            },
            cancellationToken);
}
