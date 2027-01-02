using System.Collections.Concurrent;
using Amazon.SQS;
using Amazon.SQS.Model;

namespace HookR.Sinks.Aws;

/// <summary>
/// Sends one message to an SQS queue (card P-13). For a FIFO queue the idempotency key is also the deduplication id, so SQS
/// drops a replay that arrives within its five-minute window. HookR still promises no order.
/// </summary>
internal sealed class SqsSink(IAwsClients clients) : AwsSink(AwsDestination.SqsKind)
{
    // A queue's URL never changes, so it is looked up once.
    private readonly ConcurrentDictionary<string, string> _urls = new();

    protected override async Task SendAsync(AwsDestination destination, string body, string idempotencyKey, CancellationToken cancellationToken)
    {
        var client = clients.Sqs(destination.Region);
        await client.SendMessageAsync(
            new SendMessageRequest
            {
                QueueUrl = await UrlAsync(client, destination, cancellationToken).ConfigureAwait(false),
                MessageBody = body,
                MessageAttributes = new() { [KeyAttribute] = new() { DataType = TextType, StringValue = idempotencyKey } },
                MessageGroupId = destination.MessageGroup,
                MessageDeduplicationId = destination.MessageGroup is null ? null : idempotencyKey,
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> UrlAsync(IAmazonSQS client, AwsDestination destination, CancellationToken cancellationToken)
    {
        if (_urls.TryGetValue(destination.Arn, out var known))
        {
            return known;
        }

        var found = await client.GetQueueUrlAsync(
            new GetQueueUrlRequest { QueueName = destination.Name, QueueOwnerAWSAccountId = destination.Account }, cancellationToken).ConfigureAwait(false);
        return _urls.GetOrAdd(destination.Arn, found.QueueUrl);
    }
}
