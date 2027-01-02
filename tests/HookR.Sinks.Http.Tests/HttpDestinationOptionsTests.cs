using HookR.Core.Delivery;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace HookR.Sinks.Http.Tests;

/// <summary>What startup accepts as an allowlist (card P-12, ADR 0009). The database is <c>db.internal</c> on port 5432.</summary>
public sealed class HttpDestinationOptionsTests
{
    private static readonly Dictionary<string, string[][]> Dns = new()
    {
        ["db.internal"] = [["10.0.0.5", "fd12::5"]],
        ["db-alias.internal"] = [["10.0.0.5"]],
        ["orders.internal"] = [["10.0.0.9"]],
    };

    [Theory]
    [InlineData("orders.internal:8443")]
    [InlineData("Orders.Internal:443")]
    [InlineData("10.0.0.9:8443")]
    [InlineData("[fd12::9]:8443")]
    [InlineData("not-in-dns-yet.internal:5432")]
    [InlineData("orders.internal:5432")]    // the database's port on another machine
    [InlineData("db.internal:8443")]        // another service on the database's machine
    public void A_host_and_port_that_is_not_the_database_passes(string pair) => Problems(pairs: [pair]).ShouldBeEmpty();

    [Theory]
    [InlineData("orders.internal")]
    [InlineData("orders.internal:")]
    [InlineData("orders.internal:0")]
    [InlineData("orders.internal:65536")]
    [InlineData("orders.internal:+443")]
    [InlineData("orders.internal:https")]
    [InlineData(":8443")]
    [InlineData("*.internal:8443")]
    [InlineData("https://orders.internal:8443")]
    [InlineData("orders.internal:8443/path")]
    [InlineData("user@orders.internal:8443")]
    [InlineData("orders internal:8443")]
    [InlineData("fd12::9:8443")]            // without brackets, the port could be part of the address
    [InlineData("10.0.0.0/8:443")]
    [InlineData("[orders.internal:8443")]
    [InlineData("")]
    [InlineData(null)]
    public void A_malformed_pair_fails_startup(string? pair) =>
        Problems(pairs: [pair!]).ShouldHaveSingleItem().ShouldContain("is not a host and a port");

    [Theory]
    [InlineData("169.254.169.254:80")]
    [InlineData("169.254.170.2:80")]
    [InlineData("[fd00:ec2::254]:80")]
    [InlineData("[::ffff:169.254.169.254]:80")]
    [InlineData("[64:ff9b::a9fe:a9fe]:80")]
    [InlineData("0.0.0.0:443")]
    [InlineData("[fe80::1]:443")]
    public void A_pair_on_a_metadata_or_link_local_address_fails_startup(string pair) =>
        Problems(pairs: [pair]).ShouldHaveSingleItem().ShouldContain("address HookR never delivers to");

    [Theory]
    [InlineData("db.internal:5432")]
    [InlineData("DB.internal:5432")]
    [InlineData("10.0.0.5:5432")]           // its address
    [InlineData("[::ffff:10.0.0.5]:5432")]  // the same address, written as IPv6
    [InlineData("[fd12::5]:5432")]          // its other address
    [InlineData("db-alias.internal:5432")]  // another name for it
    public void A_pair_that_is_the_database_fails_startup(string pair) =>
        Problems(pairs: [pair]).ShouldHaveSingleItem().ShouldContain("is HookR's own database");

    [Theory]
    [InlineData("10.20.0.0/16")]
    [InlineData("10.0.0.8/30")]
    [InlineData("fd13::/16")]
    [InlineData("127.0.0.0/8")]
    public void A_range_passes_only_with_the_switch(string range)
    {
        Problems(networks: [range], allowRanges: true).ShouldBeEmpty();
        Problems(networks: [range], allowRanges: false).ShouldHaveSingleItem()
            .ShouldBe("HookR:Http:AllowedNetworks needs HookR:Http:AllowNetworkRanges to be true, because a range allows every service in it.");
    }

    [Theory]
    [InlineData("0.0.0.0/0", "never delivers to")]
    [InlineData("::/0", "never delivers to")]
    [InlineData("169.254.0.0/16", "never delivers to")]
    [InlineData("169.254.169.254/32", "never delivers to")]
    [InlineData("128.0.0.0/1", "never delivers to")]
    [InlineData("fd00::/8", "never delivers to")]   // holds fd00:ec2::254
    [InlineData("fc00::/7", "never delivers to")]
    [InlineData("10.0.0.0/8", "covers HookR's own database")]
    [InlineData("10.0.0.5/32", "covers HookR's own database")]
    [InlineData("fd12::/16", "covers HookR's own database")]
    [InlineData("10.0.0.1/8", "is not a range in CIDR form")]
    [InlineData("10.0.0.0", "is not a range in CIDR form")]
    [InlineData("10.0.0.0/33", "is not a range in CIDR form")]
    [InlineData("orders.internal/24", "is not a range in CIDR form")]
    [InlineData("::ffff:10.0.0.0/104", "must be written as an IPv4 range")]
    public void A_range_that_is_malformed_or_covers_what_it_may_not_fails_startup(string range, string expected) =>
        Problems(networks: [range], allowRanges: true).ShouldHaveSingleItem().ShouldContain(expected);

    [Fact]
    public void When_the_database_cannot_be_looked_up_an_entry_that_needs_it_fails_and_others_pass()
    {
        Problems(pairs: ["10.0.0.5:5432"], database: "gone.internal").ShouldHaveSingleItem().ShouldContain("could not be looked up");
        Problems(pairs: ["10.0.0.5:5432"], database: "not a host").ShouldHaveSingleItem().ShouldContain("could not be looked up");
        Problems(networks: ["10.20.0.0/16"], allowRanges: true, database: "gone.internal").ShouldHaveSingleItem().ShouldContain("could not be looked up");
        Problems(pairs: ["orders.internal:8443"], database: "gone.internal").ShouldBeEmpty();
        Problems(database: "gone.internal").ShouldBeEmpty();
    }

    [Fact]
    public void A_list_without_a_named_database_fails_and_no_list_at_all_passes()
    {
        Problems(pairs: ["orders.internal:8443"], database: null).ShouldHaveSingleItem().ShouldContain("did not say where its database is");
        Problems(database: null).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("10.0.0.5", "10.0.0.5:5432")]
    [InlineData("10.0.0.5:6543", "10.0.0.5:6543")]
    [InlineData("fd12::5", "[fd12::5]:5432")]
    [InlineData("[fd12::5]:6543", "[fd12::5]:6543")]
    public void A_database_is_protected_on_its_own_port_or_the_shared_one(string server, string pair) =>
        Problems(pairs: [pair], database: server).ShouldHaveSingleItem().ShouldContain("is HookR's own database");

    [Fact]
    public void The_registration_validates_at_startup_and_adds_one_sink_and_one_validator()
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IOutboundSecretProvider, NoSecrets>();
        services.AddHookRHttpSink().Configure(options => options.AllowedDestinations.Add("169.254.169.254:80"));
        services.AddHookRHttpSink();
        using var provider = services.BuildServiceProvider();

        var error = Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());
        error.Message.ShouldContain("'169.254.169.254:80'");
        provider.GetServices<IDestinationSink>().ShouldHaveSingleItem().Kind.ShouldBe("http");
        provider.GetServices<IDestinationValidator>().ShouldHaveSingleItem().Kind.ShouldBe("http");
    }

    private static IReadOnlyList<string> Problems(
        string[]? pairs = null, string[]? networks = null, bool allowRanges = false, string? database = "db.internal")
    {
        var options = new HttpDestinationOptions { AllowNetworkRanges = allowRanges };
        foreach (var pair in pairs ?? [])
        {
            options.AllowedDestinations.Add(pair);
        }

        foreach (var network in networks ?? [])
        {
            options.AllowedNetworks.Add(network);
        }

        if (database is not null)
        {
            options.ProtectDatabase(database, 5432);
        }

        return [.. new HttpDestinationOptionsValidator(new FakeNetwork(Dns)).Validate(null, options).Failures ?? []];
    }

    private sealed class NoSecrets : IOutboundSecretProvider
    {
        public ValueTask<IReadOnlyList<ReadOnlyMemory<byte>>?> ResolveAsync(IReadOnlyList<string> references, CancellationToken cancellationToken) => default;
    }
}
