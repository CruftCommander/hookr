using System.Security.Cryptography;
using System.Text.Json;
using HookR.Core.Routing;
using Shouldly;

namespace HookR.Sinks.Http.Tests;

/// <summary>What a subscription to an HTTP destination may hold, and what the admin API may show of it (card P-11).</summary>
public sealed class HttpDestinationValidatorTests
{
    private readonly HttpDestinationValidator _validator = new(FakeNetwork.Connector(dns: new() { ["*"] = ["93.184.215.14"] }));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("https://example.com/hooks/in?a=1&b=2")]
    [InlineData("https://example.com:8443/in")]
    [InlineData("https://93.184.215.14/in")]
    public async Task An_https_url_with_a_named_secret_is_valid(string url)
    {
        (await ProblemsAsync(new { url })).ShouldBeEmpty();
        (await ProblemsAsync(new { url }, "config:new", "config:old")).ShouldBeEmpty();
        _validator.Kind.ShouldBe("http");
    }

    [Theory]
    [InlineData("http://example.com/in", "url must use https.")]
    [InlineData("ftp://example.com/in", "url must use https.")]
    [InlineData("https://user:hidden-part@example.com/in", "url must not hold a user name or a password.")]
    [InlineData("https://user@example.com/in", "url must not hold a user name or a password.")]
    [InlineData("https://example.com/in#hidden-part", "url must not have a fragment.")]
    [InlineData("https://example.com/in#", "url must not have a fragment.")]
    [InlineData("/hooks/hidden-part", null)]
    [InlineData("example.com/hidden-part", "url is not an absolute URL.")]
    [InlineData("https://exa mple.com/hidden-part", "url is not an absolute URL.")]
    [InlineData("https://example.com/in\r\nhidden-part: 1", "url is not an absolute URL.")]
    [InlineData("", "url is not an absolute URL.")]
    public async Task Any_other_url_is_refused_without_being_repeated(string url, string? expected)
    {
        var problem = (await ProblemsAsync(new { url })).ShouldHaveSingleItem();

        // A rooted path is a file URL on Linux and not absolute on Windows; both are refused.
        problem.ShouldBeOneOf(expected is null ? ["url must use https.", "url is not an absolute URL."] : [expected]);
        problem.ShouldNotContain("hidden-part");
    }

    [Fact]
    public async Task Settings_are_one_url_and_nothing_else()
    {
        (await ProblemsAsync(new { })).ShouldBe(["url is required, as text."]);
        (await ProblemsAsync(new { url = 1 })).ShouldBe(["url is required, as text."]);
        (await ProblemsAsync("https://example.com")).ShouldBe(["url is required, as text."]);
        (await ProblemsAsync(new { url = "https://example.com", headers = new { a = "b" } })).ShouldBe(["url is the only setting an http destination has."]);
    }

    [Fact]
    public async Task At_least_one_signing_secret_is_required_and_it_is_named_never_given()
    {
        (await _validator.ValidateAsync(New(new { url = "https://example.com" }), Ct))
            .ShouldBe(["An http destination needs at least one signing secret. HookR sends nothing unsigned."]);

        var secret = "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        (await ProblemsAsync(new { url = "https://example.com" }, secret)).ShouldHaveSingleItem().ShouldNotContain(secret);

        // Every problem is reported at once.
        (await _validator.ValidateAsync(New(new { url = "http://example.com" }), Ct)).Count.ShouldBe(2);
        await Should.ThrowAsync<ArgumentNullException>(() => _validator.ValidateAsync(null!, Ct));
    }

    [Theory]
    [InlineData("https://example.com/hooks/T0/B0/hidden-part?token=hidden-part", "https://example.com/***")]
    [InlineData("https://orders.internal:8443", "https://orders.internal:8443/***")]
    [InlineData("https://user:hidden-part@example.com/in", "***")]
    public async Task Masking_shows_only_the_host_and_a_masked_url_cannot_be_saved_back(string url, string expected)
    {
        var masked = _validator.Mask(new SubscriptionDestination("http", JsonSerializer.SerializeToElement(new { url })));

        masked.Kind.ShouldBe("http");
        masked.Settings.EnumerateObject().ShouldHaveSingleItem().Name.ShouldBe("url");
        masked.Settings.GetProperty("url").GetString().ShouldBe(expected);
        (await _validator.ValidateAsync(New(masked.Settings, "config:orders"), Ct)).ShouldHaveSingleItem();
        Should.Throw<ArgumentNullException>(() => _validator.Mask(null!));
    }

    [Theory]
    [InlineData("https://example.com/hooks/orders?token=hidden-part", "https://example.com/hooks/orders")]
    [InlineData("https://EXAMPLE.com:443/hooks/orders", "https://example.com/hooks/orders")]
    [InlineData("https://example.com:8443/hooks/orders", "https://example.com:8443/hooks/orders")]
    [InlineData("https://example.com/hooks/Orders", "https://example.com/hooks/Orders")]
    [InlineData("https://example.com", "https://example.com/")]
    [InlineData("https://m\u00fcnchen.example/\u00fc%2Fa", "https://xn--mnchen-3ya.example/%C3%BC%2Fa")]
    [InlineData("https://[2001:DB8::1]:8443/in", "https://[2001:db8::1]:8443/in")]
    [InlineData("http://example.com/hooks", null)]
    public void The_key_is_the_scheme_host_port_and_path_and_never_the_query(string url, string? expected)
    {
        _validator.KeyFor(new SubscriptionDestination("http", JsonSerializer.SerializeToElement(new { url }))).ShouldBe(expected);
        Should.Throw<ArgumentNullException>(() => _validator.KeyFor(null!));
    }

    private Task<IReadOnlyList<string>> ProblemsAsync(object settings, params string[] references) =>
        _validator.ValidateAsync(New(settings, references.Length == 0 ? ["config:orders"] : references), Ct);

    private static Subscription New(object settings, params string[] references) => new(
        Guid.CreateVersion7(),
        "github",
        ["*"],
        new Dictionary<string, string>(),
        new SubscriptionDestination("http", JsonSerializer.SerializeToElement(settings)),
        references,
        MaxAttempts: 10,
        MaxAge: TimeSpan.FromHours(24),
        Paused: false,
        CreatedAt: DateTimeOffset.UnixEpoch,
        UpdatedAt: DateTimeOffset.UnixEpoch);
}
