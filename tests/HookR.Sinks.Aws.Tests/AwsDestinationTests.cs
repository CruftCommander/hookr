using System.Text.Json;
using Amazon;
using HookR.Core.Delivery;
using HookR.Core.Routing;
using Shouldly;

namespace HookR.Sinks.Aws.Tests;

/// <summary>What an <c>sqs</c> or <c>sns</c> destination may say (card P-13). The account number is a made-up one.</summary>
public sealed class AwsDestinationTests
{
    private const string Queue = "arn:aws:sqs:us-east-1:111122223333:orders";
    private const string Fifo = Queue + ".fifo";
    private const string Topic = "arn:aws:sns:eu-west-1:111122223333:orders";

    [Theory]
    [InlineData("sqs", Queue, "orders", "us-east-1")]
    [InlineData("sqs", "arn:aws-cn:sqs:cn-north-1:111122223333:a_b-C9", "a_b-C9", "cn-north-1")]
    [InlineData("sns", Topic, "orders", "eu-west-1")]
    [InlineData("sns", "arn:aws-us-gov:sns:us-gov-west-1:111122223333:orders", "orders", "us-gov-west-1")]
    public async Task An_ARN_gives_the_region_the_account_and_the_name(string kind, string arn, string name, string region)
    {
        AwsDestination.Read(kind, Json(new { arn }), out var destination).ShouldBeNull();

        destination.ShouldNotBeNull();
        (destination.Arn, destination.Name, destination.Account, destination.Region.SystemName, destination.MessageGroup)
            .ShouldBe((arn, name, "111122223333", region, null));
        (await ProblemsAsync(kind, new { arn })).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("orders")]
    [InlineData("a")]
    [InlineData("!\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~")]
    public async Task A_FIFO_queue_needs_a_message_group(string messageGroup)
    {
        AwsDestination.Read("sqs", Json(new { arn = Fifo, messageGroup }), out var destination).ShouldBeNull();

        destination!.MessageGroup.ShouldBe(messageGroup);
        (await ProblemsAsync("sqs", new { arn = Fifo, messageGroup })).ShouldBeEmpty();
        (await ProblemsAsync("sqs", new { arn = Fifo })).ShouldBe(["messageGroup is required for a FIFO queue."]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("two words")]
    [InlineData("bestellungen-ü")]
    [InlineData("line\n")]
    [InlineData(7)]
    [InlineData(null)]
    public async Task A_message_group_SQS_would_refuse_is_refused(object? messageGroup) =>
        (await ProblemsAsync("sqs", new { arn = Fifo, messageGroup }))
            .ShouldBe(["messageGroup must be 1 to 128 letters, digits, or punctuation marks, with no space."]);

    [Fact]
    public async Task A_message_group_has_at_most_128_characters()
    {
        (await ProblemsAsync("sqs", new { arn = Fifo, messageGroup = new string('g', 128) })).ShouldBeEmpty();
        (await ProblemsAsync("sqs", new { arn = Fifo, messageGroup = new string('g', 129) })).ShouldHaveSingleItem().ShouldStartWith("messageGroup must be");
    }

    [Theory]
    [InlineData("sqs", Queue)]
    [InlineData("sns", Topic)]
    public async Task Only_a_FIFO_queue_takes_a_message_group(string kind, string arn) =>
        (await ProblemsAsync(kind, new { arn, messageGroup = "orders" })).ShouldBe(["messageGroup is only for a FIFO queue."]);

    [Theory]
    [InlineData("sqs", Topic, "arn must name the service sqs.")]
    [InlineData("sns", Queue, "arn must name the service sns.")]
    [InlineData("sns", Topic + ".fifo", "arn names a FIFO topic. HookR sends to standard topics only.")]
    [InlineData("sqs", "arn:aws:sqs:us-east-99:111122223333:orders", "arn names a region that HookR does not know in that partition.")]
    [InlineData("sqs", "arn:aws:sqs:cn-north-1:111122223333:orders", "arn names a region that HookR does not know in that partition.")]
    [InlineData("sqs", "", "arn is not the ARN of an SQS queue.")]
    [InlineData("sqs", "orders", "arn is not the ARN of an SQS queue.")]
    [InlineData("sqs", "https://sqs.us-east-1.amazonaws.com/111122223333/orders", "arn is not the ARN of an SQS queue.")]
    [InlineData("sqs", "arn:aws:sqs:us-east-1:1111:orders", "arn is not the ARN of an SQS queue.")]
    [InlineData("sqs", "arn:aws:sqs:us-east-1:111122223333:", "arn is not the ARN of an SQS queue.")]
    [InlineData("sqs", "arn:aws:sqs:us-east-1:111122223333:*", "arn is not the ARN of an SQS queue.")]
    [InlineData("sqs", "arn:aws:sqs:us-east-1:111122223333:or ders", "arn is not the ARN of an SQS queue.")]
    [InlineData("sqs", Queue + "\n", "arn is not the ARN of an SQS queue.")]
    [InlineData("sqs", "arn:aws:sqs:evil.example/:111122223333:orders", "arn names a region that HookR does not know in that partition.")]
    [InlineData("sqs", "arn:aws:lambda:us-east-1:111122223333:orders", "arn must name the service sqs.")]
    [InlineData("sqs", "ARN:aws:sqs:us-east-1:111122223333:orders", "arn is not the ARN of an SQS queue.")]
    [InlineData("sqs", "arn:aws:sqs:us-east-1:11112222333x:orders", "arn is not the ARN of an SQS queue.")]
    [InlineData("sqs", "arn:aws:sqs:us-east-1:111122223333:.fifo", "arn is not the ARN of an SQS queue.")]
    [InlineData("sqs", "arn:aws:sqs:us-east-1:111122223333:a.b", "arn is not the ARN of an SQS queue.")]
    [InlineData("sns", Topic + ":8a7b", "arn is not the ARN of an SNS topic.")]
    public async Task Any_other_ARN_is_refused_without_being_repeated(string kind, string arn, string expected)
    {
        (await ProblemsAsync(kind, new { arn })).ShouldBe([expected]);

        AwsDestination.Read(kind, Json(new { arn }), out var destination);
        destination.ShouldBeNull();
    }

    [Theory]
    [InlineData("sqs", "sqs", "us-east-1", 80)]
    [InlineData("sns", "sns", "us-east-1", 256)]
    public async Task A_name_has_the_length_its_service_allows(string kind, string service, string region, int longest)
    {
        var start = $"arn:aws:{service}:{region}:111122223333:";

        (await ProblemsAsync(kind, new { arn = start + new string('q', longest) })).ShouldBeEmpty();
        (await ProblemsAsync(kind, new { arn = start + new string('q', longest + 1) })).ShouldHaveSingleItem().ShouldStartWith("arn is not the ARN of");
    }

    [Fact]
    public async Task Settings_are_the_ARN_and_the_message_group_and_nothing_else()
    {
        foreach (var settings in new object[] { new { }, new { arn = 7 }, new { queue = Queue }, "orders" })
        {
            (await ProblemsAsync("sqs", settings)).ShouldBe(["arn is required, as text."]);
        }

        // So nobody can add an address, or leave a credential in the database.
        foreach (var settings in new object[] { new { arn = Queue, serviceUrl = "https://evil.example" }, new { arn = Queue, secretKey = "x" }, new Dictionary<string, string> { ["arn"] = Queue, ["ARN"] = Queue } })
        {
            (await ProblemsAsync("sqs", settings)).ShouldBe(["arn and messageGroup are the only settings an sqs destination has."]);
        }
    }

    [Fact]
    public void Masking_shows_valid_settings_and_hides_any_others()
    {
        var validator = new AwsDestinationValidator("sqs");
        var valid = new SubscriptionDestination("sqs", Json(new { arn = Fifo, messageGroup = "orders" }));

        validator.Mask(valid).ShouldBe(valid);
        validator.Mask(new SubscriptionDestination("sqs", Json(new { arn = Queue, secretKey = "do-not-show" }))).Settings.GetRawText().ShouldBe("""{"arn":"***"}""");
        Should.Throw<ArgumentNullException>(() => validator.Mask(null!));
    }

    [Fact]
    public void The_key_is_the_ARN_whatever_the_message_group()
    {
        var validator = new AwsDestinationValidator("sqs");

        validator.KeyFor(new SubscriptionDestination("sqs", Json(new { arn = Fifo, messageGroup = "orders" }))).ShouldBe(Fifo);
        validator.KeyFor(new SubscriptionDestination("sqs", Json(new { arn = Fifo, messageGroup = "billing" }))).ShouldBe(Fifo);
        validator.KeyFor(new SubscriptionDestination("sqs", Json(new { arn = "orders" }))).ShouldBeNull();
        Should.Throw<ArgumentNullException>(() => validator.KeyFor(null!));
    }

    private static JsonElement Json(object settings) => JsonSerializer.SerializeToElement(settings);

    private static Task<IReadOnlyList<string>> ProblemsAsync(string kind, object settings) => new AwsDestinationValidator(kind).ValidateAsync(
        new Subscription(
            Guid.CreateVersion7(), "github", ["*"], new Dictionary<string, string>(), new SubscriptionDestination(kind, Json(settings)), [], 10, TimeSpan.FromHours(24), false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
        TestContext.Current.CancellationToken);
}
