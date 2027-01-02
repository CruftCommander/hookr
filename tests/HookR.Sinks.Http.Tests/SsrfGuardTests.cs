using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Envelope;
using HookR.Core.Routing;
using Microsoft.Extensions.Options;
using Shouldly;

namespace HookR.Sinks.Http.Tests;

/// <summary>The address check on real attempts (card P-12, ADR 0009): what the sink looked up, and where it connected.</summary>
public sealed class SsrfGuardTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("https://private.test/", "10.0.0.5")]
    [InlineData("https://loopback.test/", "127.0.0.1")]
    [InlineData("https://metadata.test/", "169.254.169.254")]
    [InlineData("https://mapped.test/", "::ffff:10.0.0.5")]
    [InlineData("https://local6.test/", "fd12::5")]
    public async Task A_name_that_resolves_to_a_blocked_address_fails_and_nothing_connects(string url, string address)
    {
        var network = new FakeNetwork(new() { ["*"] = [[address]] });

        (await SendAsync(FakeNetwork.Connector(network), url)).ShouldBe(DeliveryAttemptResult.Failure("blocked_address"));

        network.Dialed.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("https://127.0.0.1/")]
    [InlineData("https://[::1]/")]
    [InlineData("https://[::ffff:127.0.0.1]/")]
    [InlineData("https://2130706433/")]     // 127.0.0.1 as one number
    [InlineData("https://0x7f.1/")]         // and in hex, shortened
    [InlineData("https://0177.0.0.1/")]     // and in octal
    [InlineData("https://169.254.169.254/latest/meta-data/")]
    [InlineData("https://[fd00:ec2::254]/")]
    public async Task An_address_in_the_url_is_checked_however_it_is_written(string url)
    {
        var network = new FakeNetwork([]);

        (await SendAsync(FakeNetwork.Connector(network), url)).ShouldBe(DeliveryAttemptResult.Failure("blocked_address"));

        network.Dialed.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_listed_name_that_resolves_to_the_metadata_address_is_still_refused()
    {
        var network = new FakeNetwork(new() { ["orders.internal"] = [["169.254.169.254"]] });

        (await SendAsync(FakeNetwork.Connector(network, "orders.internal:443"), "https://orders.internal/")).ShouldBe(DeliveryAttemptResult.Failure("blocked_address"));

        network.Dialed.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_listed_pair_is_reached_on_its_own_port_and_refused_on_another()
    {
        var network = new FakeNetwork(new() { ["orders.internal"] = [["10.0.0.9"]] });
        var connector = FakeNetwork.Connector(network, "orders.internal:8443");

        (await SendAsync(connector, "https://orders.internal:9443/")).ShouldBe(DeliveryAttemptResult.Failure("blocked_address"));
        (await SendAsync(connector, "https://orders.internal/")).ShouldBe(DeliveryAttemptResult.Failure("blocked_address"));
        (await SendAsync(connector, "https://10.0.0.9:8443/")).ShouldBe(DeliveryAttemptResult.Failure("blocked_address"), "the address itself is not listed");
        network.Dialed.ShouldBeEmpty();

        (await SendAsync(connector, "https://ORDERS.internal:8443/")).ErrorCode.ShouldNotBe("blocked_address");
        network.Dialed.ShouldBe(["10.0.0.9:8443"]);
    }

    [Fact]
    public async Task A_resolver_that_turns_private_after_the_check_never_gets_its_private_address_dialed()
    {
        // Public for the lookup that is checked, private for any later one: DNS rebinding.
        var network = new FakeNetwork(new() { ["rebind.test"] = [["93.184.215.14"], ["127.0.0.1"]] });
        var connector = FakeNetwork.Connector(network);

        await SendAsync(connector, "https://rebind.test/");
        network.Lookups.ShouldBe(1, "one connection makes one lookup");
        network.Dialed.ShouldBe(["93.184.215.14:443"]);

        // The next connection looks up again, and is checked again.
        (await SendAsync(connector, "https://rebind.test/")).ShouldBe(DeliveryAttemptResult.Failure("blocked_address"));
        network.Dialed.ShouldBe(["93.184.215.14:443"]);
    }

    [Theory]
    [InlineData("93.184.215.14", "10.0.0.5")]
    [InlineData("10.0.0.5", "93.184.215.14")]
    public async Task A_host_with_one_public_and_one_private_address_is_refused(string first, string second)
    {
        var network = new FakeNetwork(new() { ["mixed.test"] = [[first, second]] });

        (await SendAsync(FakeNetwork.Connector(network), "https://mixed.test/")).ShouldBe(DeliveryAttemptResult.Failure("blocked_address"));

        network.Dialed.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_next_checked_address_is_tried_when_one_is_down_and_a_failed_lookup_is_connect_failed()
    {
        var network = new FakeNetwork(new() { ["two.test"] = [["93.184.215.14", "93.184.215.15"]] }) { Down = { "93.184.215.14" } };
        var connector = FakeNetwork.Connector(network);

        await SendAsync(connector, "https://two.test/");
        network.Dialed.ShouldBe(["93.184.215.14:443", "93.184.215.15:443"]);

        network.Down.Add("93.184.215.15");
        (await SendAsync(connector, "https://two.test/")).ShouldBe(DeliveryAttemptResult.Failure("connect_failed"));
        (await SendAsync(connector, "https://nowhere.test/")).ShouldBe(DeliveryAttemptResult.Failure("connect_failed"));
    }

    [Fact]
    public async Task A_host_that_is_not_a_host_name_is_refused_without_a_lookup()
    {
        var network = new FakeNetwork(new() { ["*"] = [["93.184.215.14"]] });

        (await FakeNetwork.Connector(network).ResolveAllowedAsync("not a host", 443, Ct)).ShouldBeNull();

        network.Lookups.ShouldBe(0);
    }

    [Fact]
    public async Task The_real_resolver_returns_an_address_as_itself_and_looks_a_name_up()
    {
        var resolver = new SystemHostAddresses();

        (await resolver.ResolveAsync("10.0.0.5", Ct)).ShouldBe([System.Net.IPAddress.Parse("10.0.0.5")]);
        (await resolver.ResolveAsync("localhost", Ct)).ShouldAllBe(address => System.Net.IPAddress.IsLoopback(address));
    }

    [Fact]
    public async Task A_redirect_to_a_private_address_is_not_followed()
    {
        await using var server = await HttpsServer.StartAsync(Ct);
        server.Respond = context =>
        {
            context.Response.StatusCode = 307;
            context.Response.Headers.Location = "https://127.0.0.1/";
            return Task.CompletedTask;
        };
        var options = new HttpDestinationOptions { AllowedDestinations = { $"localhost:{server.Port}" } };
        using var sink = new HttpSink(new OneSecret(), TimeProvider.System, new DestinationConnector(Options.Create(options), new SystemHostAddresses(), new TcpDialer()), server.Trust());

        (await sink.SendAsync(Message(server.Url("/")), Ct)).ShouldBe(DeliveryAttemptResult.Failure("http_307"));

        server.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public void Every_connection_goes_through_the_check_and_no_proxy_can_stand_in_for_it()
    {
        using var handler = HttpSink.CreateHandler(FakeNetwork.Connector(new FakeNetwork([])), new ServerTrust());

        handler.ConnectCallback.ShouldNotBeNull();
        handler.UseProxy.ShouldBeFalse();
        handler.AllowAutoRedirect.ShouldBeFalse();
    }

    [Theory]
    [InlineData("https://private.test/", "url leads to an address that HookR may not deliver to. An internal service must be listed in the deployment's configuration.")]
    [InlineData("https://127.0.0.1/", "url leads to an address that HookR may not deliver to. An internal service must be listed in the deployment's configuration.")]
    [InlineData("https://nowhere.test/", "url has a host that could not be looked up.")]
    [InlineData("https://public.test/", null)]
    [InlineData("https://orders.internal:8443/", null)]
    public async Task Saving_a_subscription_applies_the_same_rules_and_names_no_address(string url, string? expected)
    {
        var network = new FakeNetwork(new() { ["private.test"] = [["10.0.0.5"]], ["public.test"] = [["93.184.215.14"]], ["orders.internal"] = [["10.0.0.9"]] });
        var validator = new HttpDestinationValidator(FakeNetwork.Connector(network, "orders.internal:8443"));
        var subscription = new Subscription(
            Guid.CreateVersion7(), "github", ["*"], new Dictionary<string, string>(), Destination(url), ["config:orders"], 10, TimeSpan.FromHours(24), false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

        var problems = await validator.ValidateAsync(subscription, Ct);

        problems.ShouldBe(expected is null ? [] : [expected]);
        problems.ShouldAllBe(problem => !problem.Contains("10.0.0.5", StringComparison.Ordinal));
        network.Dialed.ShouldBeEmpty("checking never contacts the destination");
    }

    private static async Task<DeliveryAttemptResult> SendAsync(DestinationConnector connector, string url)
    {
        using var sink = new HttpSink(new OneSecret(), TimeProvider.System, connector, new ServerTrust());
        return await sink.SendAsync(Message(url), Ct);
    }

    private static SubscriptionDestination Destination(string url) => new("http", JsonSerializer.SerializeToElement(new { url }));

    private static DestinationMessage Message(string url) => new(
        new CloudEventEnvelope(
            Guid.CreateVersion7(), "github", "github.push", DateTimeOffset.UnixEpoch, "application/json", null, new Dictionary<string, string>(), "{}"u8.ToArray()),
        Destination(url),
        ["config:orders"],
        "key-1",
        Attempt: 1);

    private sealed class OneSecret : IOutboundSecretProvider
    {
        private readonly ReadOnlyMemory<byte> _key = RandomNumberGenerator.GetBytes(32);

        public ValueTask<IReadOnlyList<ReadOnlyMemory<byte>>?> ResolveAsync(IReadOnlyList<string> references, CancellationToken cancellationToken) => new([_key]);
    }
}
