using System.Net;
using System.Text;
using System.Text.Json;
using Amazon;
using Amazon.Runtime;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Amazon.SQS;
using Amazon.SQS.Model;
using HookR.Core.Delivery;
using HookR.Core.Envelope;
using HookR.Core.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace HookR.Sinks.Aws.Tests;

/// <summary>
/// One attempt to a queue or a topic (card P-13). Most tests replace the SDK's client. The ones on errors run the real
/// client against an HTTP handler that answers as AWS does, so the SDK's own reading of an error is part of the test.
/// Nothing here contacts AWS or holds a credential.
/// </summary>
public sealed class AwsSinkTests
{
    private const string Queue = "arn:aws:sqs:us-east-1:111122223333:orders";
    private const string Topic = "arn:aws:sns:eu-west-1:111122223333:orders";
    private const string QueueUrl = "https://sqs.us-east-1.amazonaws.com/111122223333/orders";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_queue_gets_the_envelope_and_the_key()
    {
        var clients = new FakeClients();
        var message = Message("sqs", new { arn = Queue });

        (await new SqsSink(clients).SendAsync(message, Ct)).ShouldBe(DeliveryAttemptResult.Success);

        clients.Regions.ShouldBe(["us-east-1"]);
        var sent = clients.Queue.Sent.ShouldHaveSingleItem();
        sent.QueueUrl.ShouldBe(QueueUrl);
        Encoding.UTF8.GetBytes(sent.MessageBody).ShouldBe(message.Envelope.ToJson());
        sent.MessageAttributes.ShouldHaveSingleItem().Key.ShouldBe("webhook-id");
        (sent.MessageAttributes["webhook-id"].DataType, sent.MessageAttributes["webhook-id"].StringValue).ShouldBe(("String", "key-1"));
        sent.MessageGroupId.ShouldBeNull();
        sent.MessageDeduplicationId.ShouldBeNull();
    }

    [Fact]
    public async Task A_queues_address_is_looked_up_by_its_name_and_account_once()
    {
        var clients = new FakeClients();
        var sink = new SqsSink(clients);

        await sink.SendAsync(Message("sqs", new { arn = Queue }), Ct);
        await sink.SendAsync(Message("sqs", new { arn = Queue }), Ct);

        var lookup = clients.Queue.Lookups.ShouldHaveSingleItem();
        (lookup.QueueName, lookup.QueueOwnerAWSAccountId).ShouldBe(("orders", "111122223333"));
        clients.Queue.Sent.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_FIFO_queue_gets_the_message_group_and_the_key_as_its_deduplication_id()
    {
        var clients = new FakeClients();

        (await new SqsSink(clients).SendAsync(Message("sqs", new { arn = Queue + ".fifo", messageGroup = "group-7" }), Ct)).ShouldBe(DeliveryAttemptResult.Success);

        clients.Queue.Lookups.ShouldHaveSingleItem().QueueName.ShouldBe("orders.fifo");
        var sent = clients.Queue.Sent.ShouldHaveSingleItem();
        (sent.MessageGroupId, sent.MessageDeduplicationId).ShouldBe(("group-7", "key-1"));
    }

    [Fact]
    public async Task A_topic_gets_the_envelope_and_the_key()
    {
        var clients = new FakeClients();
        var message = Message("sns", new { arn = Topic });

        (await new SnsSink(clients).SendAsync(message, Ct)).ShouldBe(DeliveryAttemptResult.Success);

        clients.Regions.ShouldBe(["eu-west-1"]);
        var sent = clients.Topic.Sent.ShouldHaveSingleItem();
        sent.TopicArn.ShouldBe(Topic);
        Encoding.UTF8.GetBytes(sent.Message).ShouldBe(message.Envelope.ToJson());
        sent.MessageAttributes.ShouldHaveSingleItem().Key.ShouldBe("webhook-id");
        (sent.MessageAttributes["webhook-id"].DataType, sent.MessageAttributes["webhook-id"].StringValue).ShouldBe(("String", "key-1"));
    }

    [Theory]
    [InlineData("sqs", Queue)]
    [InlineData("sns", Topic)]
    public async Task A_message_over_1_MiB_with_its_attribute_fails_without_calling_AWS(string kind, string arn)
    {
        var clients = new FakeClients();
        var empty = Message(kind, new { arn }, string.Empty).Envelope.ToJson().Length;
        var room = 1_048_576 - empty - "webhook-idStringkey-1".Length;

        (await Sink(kind, clients).SendAsync(Message(kind, new { arn }, new string('x', room)), Ct)).ShouldBe(DeliveryAttemptResult.Success);
        clients.Calls.ShouldBeGreaterThan(0);

        var untouched = new FakeClients();
        (await Sink(kind, untouched).SendAsync(Message(kind, new { arn }, new string('x', room + 1)), Ct)).ShouldBe(DeliveryAttemptResult.Failure("message_too_large"));
        (await Sink(kind, untouched).SendAsync(Message(kind, new { arn }, new string('ü', (room / 2) + 1)), Ct)).ShouldBe(DeliveryAttemptResult.Failure("message_too_large"), "the limit is in bytes");
        untouched.Calls.ShouldBe(0);
    }

    [Theory]
    [InlineData("sqs", Topic)]
    [InlineData("sns", Queue)]
    [InlineData("sqs", Queue + ".fifo")]
    public async Task Settings_the_validator_would_refuse_send_nothing(string kind, string arn)
    {
        var clients = new FakeClients();

        (await Sink(kind, clients).SendAsync(Message(kind, new { arn }), Ct)).ShouldBe(DeliveryAttemptResult.Failure("sink_error"));

        clients.Calls.ShouldBe(0);
        await Should.ThrowAsync<ArgumentNullException>(() => Sink(kind, clients).SendAsync(null!, Ct));
    }

    [Theory]
    [InlineData(400, "RequestThrottled", "aws_throttled")]
    [InlineData(400, "ThrottlingException", "aws_throttled")]
    [InlineData(400, "KmsThrottled", "aws_throttled")]
    [InlineData(403, "AccessDeniedException", "aws_access_denied")]
    [InlineData(400, "KmsAccessDenied", "aws_access_denied")]
    [InlineData(403, "ExpiredTokenException", "aws_access_denied")]
    [InlineData(400, "QueueDoesNotExist", "aws_error")]
    [InlineData(400, "InvalidMessageContents", "aws_error")]
    [InlineData(500, "InternalError", "aws_error")]
    [InlineData(503, "ServiceUnavailable", "aws_error")]
    public async Task Each_SQS_failure_has_its_code_and_is_tried_once(int status, string error, string expected)
    {
        using var aws = new FakeAws(status, $$"""{"__type":"com.amazonaws.sqs#{{error}}","message":"no"}""", "application/x-amz-json-1.0");

        (await new SqsSink(aws).SendAsync(Message("sqs", new { arn = Queue }), Ct)).ShouldBe(DeliveryAttemptResult.Failure(expected));

        aws.Hosts.ShouldBe(["sqs.us-east-1.amazonaws.com"], "one attempt is one request, and the address follows from the region");
    }

    [Theory]
    [InlineData(429, "Throttled", "aws_throttled")]
    [InlineData(400, "KMSThrottling", "aws_throttled")]
    [InlineData(400, "Throttling", "aws_throttled")]
    [InlineData(403, "AuthorizationError", "aws_access_denied")]
    [InlineData(403, "InvalidClientTokenId", "aws_access_denied")]
    [InlineData(400, "KMSAccessDenied", "aws_access_denied")]
    [InlineData(404, "NotFound", "aws_error")]
    [InlineData(400, "InvalidParameter", "aws_error")]
    [InlineData(500, "InternalError", "aws_error")]
    public async Task Each_SNS_failure_has_its_code_and_is_tried_once(int status, string error, string expected)
    {
        using var aws = new FakeAws(
            status,
            $"""<ErrorResponse xmlns="http://sns.amazonaws.com/doc/2010-03-31/"><Error><Type>Sender</Type><Code>{error}</Code><Message>no</Message></Error><RequestId>r</RequestId></ErrorResponse>""",
            "text/xml");

        (await new SnsSink(aws).SendAsync(Message("sns", new { arn = Topic }), Ct)).ShouldBe(DeliveryAttemptResult.Failure(expected));

        aws.Hosts.ShouldBe(["sns.eu-west-1.amazonaws.com"]);
    }

    [Theory]
    [InlineData(429, "aws_throttled")]
    [InlineData(401, "aws_access_denied")]
    [InlineData(502, "aws_error")]
    public async Task A_failure_with_no_code_of_its_own_goes_by_its_status(int status, string expected)
    {
        var clients = new FakeClients { Failure = new AmazonSQSException("no") { StatusCode = (HttpStatusCode)status } };

        (await new SqsSink(clients).SendAsync(Message("sqs", new { arn = Queue }), Ct)).ShouldBe(DeliveryAttemptResult.Failure(expected));
    }

    [Theory]
    [InlineData("sqs", Queue)]
    [InlineData("sns", Topic)]
    public async Task No_connection_and_no_credentials_are_aws_error(string kind, string arn)
    {
        using var unreachable = new FakeAws(new HttpRequestException("no route to do-not-log"));
        (await Sink(kind, unreachable).SendAsync(Message(kind, new { arn }), Ct)).ShouldBe(DeliveryAttemptResult.Failure("aws_error"));
        unreachable.Hosts.Count.ShouldBe(1);

        var clients = new FakeClients { Failure = new AmazonClientException("no credentials found") };
        (await Sink(kind, clients).SendAsync(Message(kind, new { arn }), Ct)).ShouldBe(DeliveryAttemptResult.Failure("aws_error"));
    }

    [Theory]
    [InlineData("sqs", Queue)]
    [InlineData("sns", Topic)]
    public async Task A_cancelled_attempt_throws_so_the_dispatcher_can_name_it(string kind, string arn)
    {
        using var aws = new FakeAws(200, "{}", "application/json");

        await Should.ThrowAsync<OperationCanceledException>(() => Sink(kind, aws).SendAsync(Message(kind, new { arn }), new CancellationToken(canceled: true)));
    }

    [Fact]
    public void The_real_clients_are_one_for_each_region_and_never_retry()
    {
        using var clients = new AwsClients();

        foreach (var region in new[] { RegionEndpoint.USEast1, RegionEndpoint.EUWest1 })
        {
            var (queue, topic) = (clients.Sqs(region), clients.Sns(region));
            queue.ShouldBeSameAs(clients.Sqs(region));
            topic.ShouldBeSameAs(clients.Sns(region));
            (queue.Config.RegionEndpoint, queue.Config.MaxErrorRetry).ShouldBe((region, 0));
            (topic.Config.RegionEndpoint, topic.Config.MaxErrorRetry).ShouldBe((region, 0));
        }
    }

    [Fact]
    public void The_registration_adds_one_sink_and_one_validator_for_each_kind_however_often_it_runs()
    {
        using var provider = new ServiceCollection().AddHookRAwsSinks().AddHookRAwsSinks().BuildServiceProvider();

        provider.GetServices<IDestinationSink>().Select(sink => sink.Kind).ShouldBe(["sqs", "sns"]);
        provider.GetServices<IDestinationValidator>().Select(validator => validator.Kind).ShouldBe(["sqs", "sns"]);
        Should.Throw<ArgumentNullException>(() => AwsSinkExtensions.AddHookRAwsSinks(null!));
    }

    private static IDestinationSink Sink(string kind, IAwsClients clients) => kind == "sqs" ? new SqsSink(clients) : new SnsSink(clients);

    private static DestinationMessage Message(string kind, object settings, string text = "hello") => new(
        new CloudEventEnvelope(
            Guid.Parse("0197a000-0000-7000-8000-000000000001"),
            "github",
            "github.push",
            DateTimeOffset.UnixEpoch,
            "application/json",
            null,
            new Dictionary<string, string>(),
            Encoding.UTF8.GetBytes($"\"{text}\"")),
        new SubscriptionDestination(kind, JsonSerializer.SerializeToElement(settings)),
        [],
        "key-1",
        Attempt: 1);

    /// <summary>Clients that record what they are asked to send.</summary>
    private sealed class FakeClients : IAwsClients
    {
        public FakeClients()
        {
            Queue = new FakeQueue(this);
            Topic = new FakeTopic(this);
        }

        public FakeQueue Queue { get; }

        public FakeTopic Topic { get; }

        public List<string> Regions { get; } = [];

        public Exception? Failure { get; init; }

        public int Calls => Queue.Lookups.Count + Queue.Sent.Count + Topic.Sent.Count;

        public IAmazonSQS Sqs(RegionEndpoint region)
        {
            Regions.Add(region.SystemName);
            return Queue;
        }

        public IAmazonSimpleNotificationService Sns(RegionEndpoint region)
        {
            Regions.Add(region.SystemName);
            return Topic;
        }
    }

    private sealed class FakeQueue(FakeClients owner) : AmazonSQSClient(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public List<GetQueueUrlRequest> Lookups { get; } = [];

        public List<SendMessageRequest> Sent { get; } = [];

        public override Task<GetQueueUrlResponse> GetQueueUrlAsync(GetQueueUrlRequest request, CancellationToken cancellationToken = default)
        {
            Lookups.Add(request);
            return Task.FromResult(new GetQueueUrlResponse { QueueUrl = QueueUrl });
        }

        public override Task<SendMessageResponse> SendMessageAsync(SendMessageRequest request, CancellationToken cancellationToken = default)
        {
            Sent.Add(request);
            return owner.Failure is null ? Task.FromResult(new SendMessageResponse()) : Task.FromException<SendMessageResponse>(owner.Failure);
        }
    }

    private sealed class FakeTopic(FakeClients owner) : AmazonSimpleNotificationServiceClient(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public List<PublishRequest> Sent { get; } = [];

        public override Task<PublishResponse> PublishAsync(PublishRequest request, CancellationToken cancellationToken = default)
        {
            Sent.Add(request);
            return owner.Failure is null ? Task.FromResult(new PublishResponse()) : Task.FromException<PublishResponse>(owner.Failure);
        }
    }

    /// <summary>The SDK's real clients, with the production settings, over an HTTP handler that gives one fixed answer.</summary>
    private sealed class FakeAws : HttpMessageHandler, IAwsClients
    {
        private readonly Func<HttpResponseMessage> _answer;

        public FakeAws(int status, string body, string contentType) => _answer = () => new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(body, Encoding.UTF8, contentType),
        };

        public FakeAws(Exception failure) => _answer = () => throw failure;

        public List<string> Hosts { get; } = [];

        public IAmazonSQS Sqs(RegionEndpoint region) => new AmazonSQSClient(
            new AnonymousAWSCredentials(), AwsClients.OneAttempt(new AmazonSQSConfig { RegionEndpoint = region, HttpClientFactory = new Factory(this) }));

        public IAmazonSimpleNotificationService Sns(RegionEndpoint region) => new AmazonSimpleNotificationServiceClient(
            new AnonymousAWSCredentials(), AwsClients.OneAttempt(new AmazonSimpleNotificationServiceConfig { RegionEndpoint = region, HttpClientFactory = new Factory(this) }));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Hosts.Add(request.RequestUri!.Host);
            return Task.FromResult(_answer());
        }

        private sealed class Factory(HttpMessageHandler handler) : Amazon.Runtime.HttpClientFactory
        {
            public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(handler, disposeHandler: false);

            public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;
        }
    }
}
