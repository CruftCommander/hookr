using System.Net;
using System.Net.Sockets;

namespace HookR.Sinks.Http;

/// <summary>What the policy says about one address.</summary>
internal enum AddressVerdict
{
    /// <summary>An ordinary public address.</summary>
    Public,

    /// <summary>Loopback, private, or another special-purpose address: reached only when the deployment lists it.</summary>
    OnlyIfListed,

    /// <summary>Never reached, listed or not: link-local, which holds the cloud metadata services, and the like.</summary>
    Never,
}

/// <summary>
/// Which addresses the HTTP sink may connect to (card P-12, ADR 0009). The special-purpose ranges are those of the IANA
/// registries. It decides on addresses only and looks nothing up, so the caller must connect to the same addresses it
/// asked about.
/// </summary>
internal sealed class DestinationAddressPolicy
{
    private static readonly IPNetwork[] NeverNetworks = Parse(
        "0.0.0.0/32",           // unspecified: connects to this machine
        "169.254.0.0/16",       // link-local, and the metadata services of the clouds
        "224.0.0.0/4",          // multicast
        "255.255.255.255/32",   // broadcast
        "::/128",               // unspecified
        "fe80::/10",            // link-local
        "fd00:ec2::254/128",    // the AWS instance metadata service over IPv6
        "ff00::/8");            // multicast

    private static readonly IPNetwork[] ListedOnlyNetworks = Parse(
        "0.0.0.0/8",            // this network
        "10.0.0.0/8",           // private
        "100.64.0.0/10",        // carrier-grade NAT
        "127.0.0.0/8",          // loopback
        "172.16.0.0/12",        // private
        "192.0.0.0/24",         // IETF protocol assignments
        "192.0.2.0/24",         // documentation
        "192.31.196.0/24",      // AS112
        "192.52.193.0/24",      // AMT
        "192.88.99.0/24",       // 6to4 relays, deprecated
        "192.168.0.0/16",       // private
        "192.175.48.0/24",      // AS112
        "198.18.0.0/15",        // benchmarking
        "198.51.100.0/24",      // documentation
        "203.0.113.0/24",       // documentation
        "240.0.0.0/4",          // reserved

        // Global unicast IPv6 is 2000::/3, so everything outside it is special: loopback, NAT64 (64:ff9b::/96 and
        // 64:ff9b:1::/48), discard-only (100::/64), SRv6 (5f00::/16), unique local (fc00::/7), and what is unassigned.
        "::/3",
        "4000::/2",
        "8000::/1",
        "2001::/23",            // IETF protocol assignments, Teredo among them
        "2001:db8::/32",        // documentation
        "2002::/16",            // 6to4
        "2620:4f:8000::/48",    // AS112
        "3fff::/20");           // documentation

    private static readonly IPNetwork Nat64 = IPNetwork.Parse("64:ff9b::/96");
    private static readonly IPNetwork Nat64Local = IPNetwork.Parse("64:ff9b:1::/48");
    private static readonly IPNetwork SixToFour = IPNetwork.Parse("2002::/16");
    private static readonly IPNetwork Teredo = IPNetwork.Parse("2001::/32");
    private static readonly IPNetwork Compatible = IPNetwork.Parse("::/96");
    private static readonly IPNetwork Translated = IPNetwork.Parse("::ffff:0:0:0/96");

    private readonly HashSet<(string Host, int Port)> _pairs;
    private readonly IPNetwork[] _networks;

    /// <summary>Creates a policy from settings that are already valid (startup validation).</summary>
    /// <param name="pairs">The exact host and port pairs the deployment lists.</param>
    /// <param name="networks">The ranges the deployment lists.</param>
    public DestinationAddressPolicy(IEnumerable<(string Host, int Port)> pairs, IEnumerable<IPNetwork> networks)
    {
        _pairs = [.. pairs];
        _networks = [.. networks];
    }

    /// <summary>What kind of address this is, before any list. An IPv4 address inside an IPv6 one counts too.</summary>
    public static AddressVerdict Classify(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return Forms(address).Max(Verdict);
    }

    /// <summary>Whether a listed range holds any address that is never reached, so the range could only mislead.</summary>
    public static bool OverlapsNever(IPNetwork network) => NeverNetworks.Any(never => Overlap(never, network));

    /// <summary>
    /// Whether a request for this host and port may connect, given every address the host resolved to. One blocked address
    /// blocks them all: a name that mixes public and private addresses is how DNS rebinding starts.
    /// </summary>
    /// <param name="host">The host in the URL, in lowercase ASCII, without brackets.</param>
    /// <param name="port">The port in the URL.</param>
    /// <param name="addresses">Every address the host resolved to, and the only ones the caller may connect to.</param>
    public bool Allows(string host, int port, IReadOnlyCollection<IPAddress> addresses)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(addresses);
        var listed = _pairs.Contains((host, port));
        return addresses.Count > 0 && addresses.All(address => Forms(address).All(form => Verdict(form) switch
        {
            AddressVerdict.Public => true,
            AddressVerdict.OnlyIfListed => listed || _networks.Any(network => network.Contains(form)),
            _ => false,
        }));
    }

    /// <summary>
    /// The address, and the IPv4 address a gateway or tunnel would take out of it. An IPv4-mapped address is its IPv4
    /// address and nothing else, because the operating system connects over IPv4.
    /// </summary>
    private static IEnumerable<IPAddress> Forms(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            yield return address.MapToIPv4();
            yield break;
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            yield return address;
            yield break;
        }

        // A scope such as %eth0 is not part of the address that a range is compared with.
        var bytes = address.GetAddressBytes();
        var plain = new IPAddress(bytes);
        yield return plain;
        if (SixToFour.Contains(plain))
        {
            yield return new IPAddress(bytes.AsSpan(2, 4));
        }
        else if (Teredo.Contains(plain))
        {
            // Teredo writes the client's address with every bit flipped.
            yield return new IPAddress(bytes[12..].Select(b => (byte)~b).ToArray());
        }
        else if (Nat64.Contains(plain) || Nat64Local.Contains(plain) || Translated.Contains(plain)
            || (Compatible.Contains(plain) && !IPAddress.IsLoopback(plain)))
        {
            yield return new IPAddress(bytes.AsSpan(12, 4));
        }
    }

    private static AddressVerdict Verdict(IPAddress address) =>
        NeverNetworks.Any(network => network.Contains(address)) ? AddressVerdict.Never
        : ListedOnlyNetworks.Any(network => network.Contains(address)) ? AddressVerdict.OnlyIfListed
        : AddressVerdict.Public;

    // Two ranges overlap when the shorter prefix holds the other's first address.
    private static bool Overlap(IPNetwork first, IPNetwork second) =>
        first.Contains(second.BaseAddress) || second.Contains(first.BaseAddress);

    private static IPNetwork[] Parse(params string[] networks) => [.. networks.Select(network => IPNetwork.Parse(network))];
}
