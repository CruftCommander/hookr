using System.Text.Json;
using HookR.Core.Routing;
using Shouldly;

namespace HookR.Core.Tests.Routing;

/// <summary>Which subscriptions want an event (ADR 0008, decisions 1 to 3; card P-06).</summary>
public sealed class SubscriptionMatcherTests
{
    private static readonly Dictionary<string, string> NoExtensions = [];

    [Theory]
    [InlineData("github", "github.pull_request.opened", "pull_request.*", true)]
    [InlineData("github", "github.pull_request.opened", "pull_request", false)]
    [InlineData("github", "github.pull_request.opened", "push", false)]
    [InlineData("github", "github.pull_request.opened", "github.pull_request.*", false)]
    [InlineData("stripe", "stripe.customer.subscription.created", "customer.*", true)]
    public void A_pattern_is_matched_after_the_source_prefix(string source, string type, string pattern, bool matches) =>
        Match([New(source, pattern)], source, type).Count.ShouldBe(matches ? 1 : 0);

    [Fact]
    public void Any_one_pattern_is_enough()
    {
        var subscription = New("github", "push", "pull_request.*");

        Match([subscription], "github", "github.pull_request.opened").ShouldBe([subscription.Id]);
    }

    [Fact]
    public void Every_match_is_returned_in_the_order_given_paused_ones_included()
    {
        var first = New("github", "*");
        var paused = New("github", "push") with { Paused = true };
        var other = New("github", "release.*");

        Match([paused, other, first], "github", "github.push").ShouldBe([paused.Id, first.Id]);
        Match([], "github", "github.push").ShouldBeEmpty();
    }

    [Fact]
    public void Another_source_never_matches()
    {
        Match([New("stripe", "*"), New("GitHub", "*")], "github", "github.push").ShouldBeEmpty();
    }

    [Theory]
    [InlineData("stripe.push")]
    [InlineData("githubpush")]
    [InlineData("github.")]
    [InlineData("github")]
    public void A_type_without_the_source_prefix_matches_nothing(string type) =>
        Match([New("github", "*")], "github", type).ShouldBeEmpty();

    [Fact]
    public void Every_filter_entry_must_equal_the_events_attribute()
    {
        var extensions = new Dictionary<string, string> { ["region"] = "eu", ["resourceversion"] = "7" };

        Filtered(("datacontenttype", "application/json")).ShouldBeTrue();
        Filtered(("datacontenttype", "application/json"), ("region", "eu")).ShouldBeTrue();
        Filtered(("datacontenttype", "text/plain")).ShouldBeFalse();
        Filtered(("datacontenttype", "application/json"), ("region", "us")).ShouldBeFalse();
        Filtered(("region", "EU")).ShouldBeFalse("values compare by exact case");
        Filtered(("Region", "eu")).ShouldBeFalse("names compare by exact case");
        Filtered(("tenant", "a")).ShouldBeFalse("the event has no such attribute");

        bool Filtered(params (string Name, string Value)[] filter)
        {
            var subscription = New("github", "*") with { AttributeFilter = filter.ToDictionary(f => f.Name, f => f.Value) };
            return SubscriptionMatcher.Match([subscription], "github", "github.push", "application/json", extensions).Count == 1;
        }
    }

    [Fact]
    public void Missing_arguments_are_refused()
    {
        Should.Throw<ArgumentNullException>(() => SubscriptionMatcher.Match(null!, "github", "github.push", "a/b", NoExtensions));
        Should.Throw<ArgumentException>(() => SubscriptionMatcher.Match([], string.Empty, "github.push", "a/b", NoExtensions));
        Should.Throw<ArgumentException>(() => SubscriptionMatcher.Match([], "github", string.Empty, "a/b", NoExtensions));
        Should.Throw<ArgumentNullException>(() => SubscriptionMatcher.Match([], "github", "github.push", null!, NoExtensions));
        Should.Throw<ArgumentNullException>(() => SubscriptionMatcher.Match([], "github", "github.push", "a/b", null!));
    }

    private static IReadOnlyList<Guid> Match(IEnumerable<Subscription> subscriptions, string source, string type) =>
        SubscriptionMatcher.Match(subscriptions, source, type, "application/json", NoExtensions);

    private static Subscription New(string source, params string[] patterns) => new(
        Guid.CreateVersion7(),
        source,
        patterns,
        new Dictionary<string, string>(),
        new SubscriptionDestination("http", JsonSerializer.SerializeToElement(new { url = "https://example.com/hooks" })),
        SigningSecretRefs: [],
        MaxAttempts: 10,
        MaxAge: TimeSpan.FromHours(24),
        Paused: false,
        CreatedAt: DateTimeOffset.UnixEpoch,
        UpdatedAt: DateTimeOffset.UnixEpoch);
}
