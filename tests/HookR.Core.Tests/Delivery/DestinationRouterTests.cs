using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Envelope;
using HookR.Core.Routing;
using HookR.Core.Storage;
using Shouldly;

namespace HookR.Core.Tests.Delivery;

/// <summary>The router and its sink catalog (card P-09; ADR 0008, decision 4).</summary>
public sealed class DestinationRouterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_sink_for_the_destinations_kind_gets_the_message_and_its_result_is_returned()
    {
        var expected = DeliveryAttemptResult.Failure("http_503", TimeSpan.FromSeconds(30));
        var http = new StubSink("http", expected);
        var queue = new StubSink("sqs", DeliveryAttemptResult.Success);
        var reader = new StubReader(Message("http"));
        var delivery = Delivery();

        var result = await Router(reader, http, queue).DeliverAsync(delivery, Ct);

        result.ShouldBe(expected);
        http.Messages.ShouldBe([reader.Message!]);
        queue.Messages.ShouldBeEmpty();
        reader.Reads.ShouldBe([delivery]);
    }

    [Fact]
    public async Task Every_attempt_reads_the_destination_again()
    {
        var http = new StubSink("http", DeliveryAttemptResult.Failure("http_500"));
        var queue = new StubSink("sqs", DeliveryAttemptResult.Success);
        var reader = new StubReader(Message("http"));
        var router = Router(reader, http, queue);

        await router.DeliverAsync(Delivery(), Ct);
        reader.Message = Message("sqs");
        await router.DeliverAsync(Delivery(), Ct);

        http.Messages.Count.ShouldBe(1);
        queue.Messages.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("kafka")]
    [InlineData("HTTP")]
    public async Task A_kind_no_sink_serves_fails_with_no_sink(string kind)
    {
        var http = new StubSink("http", DeliveryAttemptResult.Success);

        var result = await Router(new StubReader(Message(kind)), http).DeliverAsync(Delivery(), Ct);

        result.ShouldBe(DeliveryAttemptResult.Failure("no_sink"));
        http.Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_missing_event_fails_with_content_missing_and_calls_no_sink()
    {
        var http = new StubSink("http", DeliveryAttemptResult.Success);

        var result = await Router(new StubReader(null), http).DeliverAsync(Delivery(), Ct);

        result.ShouldBe(DeliveryAttemptResult.Failure("content_missing"));
        http.Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_sinks_exception_reaches_the_dispatcher_which_gives_it_a_code()
    {
        var sink = new StubSink("http", DeliveryAttemptResult.Success) { Throws = new InvalidOperationException("boom") };

        await Should.ThrowAsync<InvalidOperationException>(() => Router(new StubReader(Message("http")), sink).DeliverAsync(Delivery(), Ct));
        await Should.ThrowAsync<ArgumentNullException>(() => Router(new StubReader(null)).DeliverAsync(null!, Ct));
    }

    [Fact]
    public void A_catalog_finds_a_sink_by_exact_kind_and_refuses_two_for_one_kind()
    {
        var http = new StubSink("http", DeliveryAttemptResult.Success);
        var catalog = new DestinationSinkCatalog([http]);

        catalog.Find("http").ShouldBeSameAs(http);
        catalog.Find("Http").ShouldBeNull();
        new DestinationSinkCatalog([]).Find("http").ShouldBeNull();

        var error = Should.Throw<ArgumentException>(() => new DestinationSinkCatalog([http, new StubSink("http", DeliveryAttemptResult.Success)]));
        error.Message.ShouldContain("More than one sink serves the destination kind 'http'.");
        Should.Throw<ArgumentNullException>(() => new DestinationSinkCatalog(null!));
        Should.Throw<ArgumentNullException>(() => catalog.Find(null!));
    }

    private static DestinationRouter Router(IDeliveryContentReader reader, params IDestinationSink[] sinks) =>
        new(reader, new DestinationSinkCatalog(sinks));

    private static DestinationMessage Message(string kind) => new(
        new CloudEventEnvelope(Guid.CreateVersion7(), "github", "github.push", Now, "application/json", null, new Dictionary<string, string>(), "{}"u8.ToArray()),
        new SubscriptionDestination(kind, JsonSerializer.SerializeToElement(new { })),
        [],
        "key-1",
        Attempt: 1);

    private static OutboxDelivery Delivery() => new(
        Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), DeliveryState.Leased, 1, Now, Now.AddMinutes(1), Guid.NewGuid(), "key-1", null, Now, null);

    private sealed class StubReader(DestinationMessage? message) : IDeliveryContentReader
    {
        public DestinationMessage? Message { get; set; } = message;

        public List<OutboxDelivery> Reads { get; } = [];

        public Task<DestinationMessage?> ReadAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
        {
            Reads.Add(delivery);
            return Task.FromResult(Message);
        }
    }

    private sealed class StubSink(string kind, DeliveryAttemptResult result) : IDestinationSink
    {
        public string Kind => kind;

        public Exception? Throws { get; init; }

        public List<DestinationMessage> Messages { get; } = [];

        public Task<DeliveryAttemptResult> SendAsync(DestinationMessage message, CancellationToken cancellationToken)
        {
            Messages.Add(message);
            return Throws is null ? Task.FromResult(result) : Task.FromException<DeliveryAttemptResult>(Throws);
        }
    }
}
