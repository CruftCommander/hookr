using System.Text;
using HookR.Core.Envelope;
using Shouldly;

namespace HookR.Core.Tests.Envelope;

public sealed class EnvelopeFactoryTests
{
    private static readonly DateTimeOffset ReceivedAt = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Id = Guid.CreateVersion7(ReceivedAt);

    [Fact]
    public void The_type_is_the_source_and_the_provider_type_and_the_time_is_the_providers()
    {
        var providerTime = ReceivedAt.AddSeconds(-3);

        var envelope = Create(new EventMetadata("invoice.paid", providerTime));

        envelope.Type.ShouldBe("billing.invoice.paid");
        envelope.Time.ShouldBe(providerTime);
        envelope.Source.ShouldBe("/hooks/billing");
        envelope.Id.ShouldBe(Id);
        envelope.Subject.ShouldBeNull();
        envelope.Extensions.ShouldBeEmpty();
    }

    [Fact]
    public void With_no_provider_time_the_time_is_when_HookR_received_it() =>
        Create(EventMetadata.Empty).Time.ShouldBe(ReceivedAt);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("two words")]
    [InlineData("tab\there")]
    public void An_unusable_provider_type_becomes_webhook(string? providerType) =>
        EnvelopeFactory.EventType("billing", providerType).ShouldBe("billing.webhook");

    [Fact]
    public void A_provider_type_that_would_overflow_the_column_becomes_webhook()
    {
        EnvelopeFactory.EventType("billing", new string('t', 200 - "billing.".Length)).Length.ShouldBe(200);
        EnvelopeFactory.EventType("billing", new string('t', 201 - "billing.".Length)).ShouldBe("billing.webhook");
    }

    [Fact]
    public void Traceparent_and_resource_version_become_extensions()
    {
        const string traceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

        var envelope = Create(EventMetadata.Empty, traceParent, "1765627200");

        envelope.Extensions.ShouldBe(new Dictionary<string, string>
        {
            [CloudEventEnvelope.TraceParentExtension] = traceParent,
            [CloudEventEnvelope.ResourceVersionExtension] = "1765627200",
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad\nvalue")]
    public void An_unusable_extension_value_is_left_out(string value) =>
        Create(EventMetadata.Empty, value, value).Extensions.ShouldBeEmpty();

    [Fact]
    public void An_extension_value_over_200_characters_is_left_out() =>
        Create(EventMetadata.Empty, resourceVersion: new string('v', 201)).Extensions.ShouldBeEmpty();

    [Fact]
    public void Create_rejects_missing_arguments()
    {
        Should.Throw<ArgumentException>(() => EnvelopeFactory.Create(Id, "", EventMetadata.Empty, ReceivedAt, "application/json", null, null, default));
        Should.Throw<ArgumentNullException>(() => EnvelopeFactory.Create(Id, "s", null!, ReceivedAt, "application/json", null, null, default));
        Should.Throw<ArgumentException>(() => EnvelopeFactory.Create(Id, "s", EventMetadata.Empty, ReceivedAt, "", null, null, default));
        Should.Throw<ArgumentException>(() => EnvelopeFactory.EventType("", "x"));
    }

    private static CloudEventEnvelope Create(EventMetadata metadata, string? traceParent = null, string? resourceVersion = null) =>
        EnvelopeFactory.Create(Id, "billing", metadata, ReceivedAt, "application/json", traceParent, resourceVersion, Encoding.UTF8.GetBytes("{}"));
}
