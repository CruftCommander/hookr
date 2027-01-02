using HookR.Core.Routing;
using Shouldly;

namespace HookR.Core.Tests.Routing;

/// <summary>The event type patterns of ADR 0008, decision 1 (card P-06).</summary>
public sealed class EventTypePatternTests
{
    [Theory]
    [InlineData("pull_request.opened", "pull_request.opened")]
    [InlineData("pull_request.*", "pull_request.opened")]
    [InlineData("customer.*", "customer.subscription.created")]
    [InlineData("customer.subscription.*", "customer.subscription.created")]
    [InlineData("*", "push")]
    [InlineData("*", "customer.subscription.created")]
    public void A_pattern_matches(string pattern, string providerType) =>
        EventTypePattern.Matches(pattern, providerType).ShouldBeTrue();

    [Theory]
    [InlineData("pull_request", "pull_request.opened")]
    [InlineData("push", "pull_request.opened")]
    [InlineData("pull_request.opened", "pull_request")]
    [InlineData("pull_request.opened", "pull_request.opened.again")]
    [InlineData("customer.*", "customer")]
    [InlineData("customer.*", "customer.")]
    [InlineData("customer.*", "customers.created")]
    [InlineData("customer.*", "old.customer.created")]
    [InlineData("Pull_Request.*", "pull_request.opened")]
    [InlineData("pull_request.Opened", "pull_request.opened")]
    [InlineData("pull*", "pull_request.opened")]
    [InlineData("*.opened", "pull_request.opened")]
    [InlineData("", "push")]
    public void A_pattern_does_not_match(string pattern, string providerType) =>
        EventTypePattern.Matches(pattern, providerType).ShouldBeFalse();

    [Theory]
    [InlineData("push")]
    [InlineData("pull_request.opened")]
    [InlineData("pull_request.*")]
    [InlineData("customer.subscription.*")]
    [InlineData("*")]
    public void A_valid_pattern(string pattern) => EventTypePattern.IsValid(pattern).ShouldBeTrue();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("pull request")]
    [InlineData("push\n")]
    [InlineData("push\u0001")]
    [InlineData("*.created")]
    [InlineData("customer.*.created")]
    [InlineData("pull*")]
    [InlineData("**")]
    [InlineData("*.*")]
    [InlineData(".*")]
    public void An_invalid_pattern(string? pattern) => EventTypePattern.IsValid(pattern).ShouldBeFalse();

    [Fact]
    public void A_missing_type_is_a_caller_bug()
    {
        Should.Throw<ArgumentException>(() => EventTypePattern.Matches("*", string.Empty));
        Should.Throw<ArgumentNullException>(() => EventTypePattern.Matches("*", null!));
    }
}
