using System.Net;
using Shouldly;

namespace HookR.Sinks.Http.Tests;

/// <summary>
/// Which addresses the HTTP sink may reach (card P-12, ADR 0009): each range by its first and last address, and, where
/// the neighbor is public, the address on either side.
/// </summary>
public sealed class DestinationAddressPolicyTests
{
    [Theory]
    [InlineData("0.0.0.0")]                         // unspecified
    [InlineData("169.254.0.0")]                     // link-local
    [InlineData("169.254.169.254")]                 // cloud metadata
    [InlineData("169.254.170.2")]                   // ECS task metadata and credentials
    [InlineData("169.254.255.255")]
    [InlineData("224.0.0.0")]                       // multicast
    [InlineData("239.255.255.255")]
    [InlineData("255.255.255.255")]                 // broadcast
    [InlineData("::")]                              // unspecified
    [InlineData("fe80::")]                          // link-local
    [InlineData("fe80::1%1")]                       // with a scope
    [InlineData("febf:ffff:ffff:ffff:ffff:ffff:ffff:ffff")]
    [InlineData("fd00:ec2::254")]                   // AWS metadata over IPv6
    [InlineData("ff00::")]                          // multicast
    [InlineData("ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff")]
    public void Never_reached_even_when_the_pair_and_every_range_are_listed(string address)
    {
        DestinationAddressPolicy.Classify(IPAddress.Parse(address)).ShouldBe(AddressVerdict.Never);
        Everything().Allows("listed", 443, [IPAddress.Parse(address)]).ShouldBeFalse();
    }

    [Theory]
    [InlineData("0.0.0.1", "0.255.255.255")]        // this network
    [InlineData("10.0.0.0", "10.255.255.255")]      // private
    [InlineData("100.64.0.0", "100.127.255.255")]   // carrier-grade NAT
    [InlineData("127.0.0.0", "127.255.255.255")]    // loopback
    [InlineData("172.16.0.0", "172.31.255.255")]    // private
    [InlineData("192.0.0.0", "192.0.0.255")]        // IETF protocol assignments
    [InlineData("192.0.2.0", "192.0.2.255")]        // documentation
    [InlineData("192.31.196.0", "192.31.196.255")]  // AS112
    [InlineData("192.52.193.0", "192.52.193.255")]  // AMT
    [InlineData("192.88.99.0", "192.88.99.255")]    // 6to4 relays
    [InlineData("192.168.0.0", "192.168.255.255")]  // private
    [InlineData("192.175.48.0", "192.175.48.255")]  // AS112
    [InlineData("198.18.0.0", "198.19.255.255")]    // benchmarking
    [InlineData("198.51.100.0", "198.51.100.255")]  // documentation
    [InlineData("203.0.113.0", "203.0.113.255")]    // documentation
    [InlineData("240.0.0.0", "255.255.255.254")]    // reserved
    [InlineData("::1", "::1")]                      // loopback
    [InlineData("64:ff9b::808:808", "64:ff9b::dfff:ffff")] // NAT64 around public IPv4 addresses
    [InlineData("64:ff9b:1::808:808", "64:ff9b:1:ffff:ffff:ffff:dfff:ffff")] // local-use NAT64
    [InlineData("100::", "100::ffff:ffff:ffff:ffff")] // discard-only
    [InlineData("100:0:0:1::", "100:0:0:1:ffff:ffff:ffff:ffff")] // dummy prefix
    [InlineData("2001:2::", "2001:2:0:ffff:ffff:ffff:ffff:ffff")] // benchmarking
    [InlineData("2001:10::", "2001:1ff:ffff:ffff:ffff:ffff:ffff:ffff")] // the rest of the protocol assignments
    [InlineData("2001:db8::", "2001:db8:ffff:ffff:ffff:ffff:ffff:ffff")] // documentation
    [InlineData("2002:808:808::", "2002:dfff:ffff:ffff:ffff:ffff:ffff:ffff")] // 6to4 around public IPv4 addresses
    [InlineData("2620:4f:8000::", "2620:4f:8000:ffff:ffff:ffff:ffff:ffff")] // AS112
    [InlineData("3fff::", "3fff:fff:ffff:ffff:ffff:ffff:ffff:ffff")] // documentation
    [InlineData("5f00::", "5f00:ffff:ffff:ffff:ffff:ffff:ffff:ffff")] // segment routing
    [InlineData("fc00::", "fdff:ffff:ffff:ffff:ffff:ffff:ffff:ffff")] // unique local
    [InlineData("fec0::", "feff:ffff:ffff:ffff:ffff:ffff:ffff:ffff")] // site-local, deprecated
    [InlineData("4000::", "4000::1")]               // not assigned to anyone
    public void Reached_only_when_the_exact_pair_is_listed(string first, string last)
    {
        var policy = new DestinationAddressPolicy([("listed", 8443)], []);
        foreach (var address in new[] { IPAddress.Parse(first), IPAddress.Parse(last) })
        {
            DestinationAddressPolicy.Classify(address).ShouldBe(AddressVerdict.OnlyIfListed, address.ToString());
            policy.Allows("listed", 8443, [address]).ShouldBeTrue(address.ToString());
            policy.Allows("listed", 443, [address]).ShouldBeFalse("another port is another pair");
            policy.Allows("other", 8443, [address]).ShouldBeFalse("another name is another pair");
        }
    }

    [Theory]
    [InlineData("1.0.0.0")]
    [InlineData("9.255.255.255")]
    [InlineData("11.0.0.0")]
    [InlineData("100.63.255.255")]
    [InlineData("100.128.0.0")]
    [InlineData("126.255.255.255")]
    [InlineData("128.0.0.0")]
    [InlineData("169.253.255.255")]
    [InlineData("169.255.0.0")]
    [InlineData("172.15.255.255")]
    [InlineData("172.32.0.0")]
    [InlineData("192.0.1.0")]
    [InlineData("192.0.3.0")]
    [InlineData("192.31.195.255")]
    [InlineData("192.31.197.0")]
    [InlineData("192.52.192.255")]
    [InlineData("192.52.194.0")]
    [InlineData("192.88.98.255")]
    [InlineData("192.88.100.0")]
    [InlineData("192.167.255.255")]
    [InlineData("192.169.0.0")]
    [InlineData("192.175.47.255")]
    [InlineData("192.175.49.0")]
    [InlineData("198.17.255.255")]
    [InlineData("198.20.0.0")]
    [InlineData("198.51.99.255")]
    [InlineData("198.51.101.0")]
    [InlineData("203.0.112.255")]
    [InlineData("203.0.114.0")]
    [InlineData("223.255.255.255")]
    [InlineData("2000::")]
    [InlineData("2001:200::")]
    [InlineData("2001:db7:ffff:ffff:ffff:ffff:ffff:ffff")]
    [InlineData("2001:db9::")]
    [InlineData("2001:ffff:ffff:ffff:ffff:ffff:ffff:ffff")]
    [InlineData("2003::")]
    [InlineData("2620:4f:7fff:ffff:ffff:ffff:ffff:ffff")]
    [InlineData("2620:4f:8001::")]
    [InlineData("3ffe:ffff:ffff:ffff:ffff:ffff:ffff:ffff")]
    [InlineData("3fff:1000::")]
    public void Every_public_neighbor_of_a_range_is_reached_without_a_list(string address)
    {
        DestinationAddressPolicy.Classify(IPAddress.Parse(address)).ShouldBe(AddressVerdict.Public);
        new DestinationAddressPolicy([], []).Allows("any", 443, [IPAddress.Parse(address)]).ShouldBeTrue();
    }

    // The verdict is the stricter of the two: the IPv6 form's own, and that of the IPv4 address inside.
    [Theory]
    [InlineData("::ffff:{0}", "Public", "OnlyIfListed", "Never")]           // IPv4-mapped is the IPv4 address itself
    [InlineData("64:ff9b::{0}", "OnlyIfListed", "OnlyIfListed", "Never")]   // NAT64
    [InlineData("64:ff9b:1::{0}", "OnlyIfListed", "OnlyIfListed", "Never")] // local-use NAT64
    [InlineData("::{0}", "OnlyIfListed", "OnlyIfListed", "Never")]          // IPv4-compatible
    [InlineData("::ffff:0:{0}", "OnlyIfListed", "OnlyIfListed", "Never")]   // IPv4-translated
    [InlineData("6to4", "OnlyIfListed", "OnlyIfListed", "Never")]
    [InlineData("teredo", "OnlyIfListed", "OnlyIfListed", "Never")]
    public void An_IPv4_address_inside_an_IPv6_one_is_checked_too(string form, string ofPublic, string ofPrivate, string ofMetadata)
    {
        foreach (var (inner, expected) in new[] { ("8.8.8.8", ofPublic), ("10.0.0.5", ofPrivate), ("127.0.0.1", ofPrivate), ("169.254.169.254", ofMetadata) })
        {
            var b = IPAddress.Parse(inner).GetAddressBytes();
            var address = IPAddress.Parse(form switch
            {
                "6to4" => $"2002:{b[0]:x2}{b[1]:x2}:{b[2]:x2}{b[3]:x2}::1",
                "teredo" => $"2001:0:4136:e378:8000:63bf:{(byte)~b[0]:x2}{(byte)~b[1]:x2}:{(byte)~b[2]:x2}{(byte)~b[3]:x2}",
                _ => string.Format(System.Globalization.CultureInfo.InvariantCulture, form, inner),
            });

            DestinationAddressPolicy.Classify(address).ToString().ShouldBe(expected, $"{inner} as {address}");
        }
    }

    [Fact]
    public void A_listed_range_allows_its_own_addresses_on_any_port_and_no_others()
    {
        var policy = new DestinationAddressPolicy([], [IPNetwork.Parse("10.20.0.0/16"), IPNetwork.Parse("fd12::/16"), IPNetwork.Parse("64:ff9b::/96"), IPNetwork.Parse("::1/128")]);

        policy.Allows("a", 443, [IPAddress.Parse("10.20.0.0")]).ShouldBeTrue();
        policy.Allows("a", 9000, [IPAddress.Parse("10.20.255.255")]).ShouldBeTrue();
        policy.Allows("a", 443, [IPAddress.Parse("::ffff:10.20.0.1")]).ShouldBeTrue("it is the same address");
        policy.Allows("a", 443, [IPAddress.Parse("10.19.255.255")]).ShouldBeFalse();
        policy.Allows("a", 443, [IPAddress.Parse("10.21.0.0")]).ShouldBeFalse();
        policy.Allows("a", 443, [IPAddress.Parse("fd12::1")]).ShouldBeTrue();
        policy.Allows("a", 443, [IPAddress.Parse("fd13::1")]).ShouldBeFalse();
        policy.Allows("a", 443, [IPAddress.IPv6Loopback]).ShouldBeTrue();

        // Listing the gateway's range does not list what is behind it.
        policy.Allows("a", 443, [IPAddress.Parse("64:ff9b::8.8.8.8")]).ShouldBeTrue();
        policy.Allows("a", 443, [IPAddress.Parse("64:ff9b::10.20.0.1")]).ShouldBeTrue();
        policy.Allows("a", 443, [IPAddress.Parse("64:ff9b::192.168.0.1")]).ShouldBeFalse();
    }

    [Fact]
    public void One_blocked_address_blocks_the_host_and_so_does_having_none()
    {
        var policy = new DestinationAddressPolicy([("listed", 443)], []);

        policy.Allows("any", 443, [IPAddress.Parse("8.8.8.8"), IPAddress.Parse("1.1.1.1")]).ShouldBeTrue();
        policy.Allows("any", 443, [IPAddress.Parse("8.8.8.8"), IPAddress.Parse("10.0.0.5")]).ShouldBeFalse();
        policy.Allows("any", 443, [IPAddress.Parse("10.0.0.5"), IPAddress.Parse("8.8.8.8")]).ShouldBeFalse();
        policy.Allows("listed", 443, [IPAddress.Parse("10.0.0.5"), IPAddress.Parse("169.254.169.254")]).ShouldBeFalse();
        policy.Allows("listed", 443, []).ShouldBeFalse();
    }

    private static DestinationAddressPolicy Everything() =>
        new([("listed", 443)], [IPNetwork.Parse("0.0.0.0/0"), IPNetwork.Parse("::/0")]);
}
