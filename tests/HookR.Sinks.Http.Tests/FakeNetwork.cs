using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace HookR.Sinks.Http.Tests;

/// <summary>
/// DNS and TCP that a test controls. A host answers with its list for the first lookup, the next list for the second, and
/// so on, and stays on the last one. <c>*</c> is any host not named. An address stands for itself, as it does for real.
/// </summary>
internal sealed class FakeNetwork(Dictionary<string, string[][]> dns) : IHostAddresses, IAddressDialer
{
    private readonly ConcurrentDictionary<string, int> _lookups = new();

    public ConcurrentQueue<string> Dialed { get; } = new();

    /// <summary>Addresses that refuse the connection.</summary>
    public HashSet<string> Down { get; } = [];

    public int Lookups => _lookups.Values.Sum();

    public static DestinationConnector Connector(Dictionary<string, string[]> dns, params string[] pairs) =>
        Connector(new FakeNetwork(dns.ToDictionary(entry => entry.Key, entry => new[] { entry.Value })), pairs);

    public static DestinationConnector Connector(FakeNetwork network, params string[] pairs) => Connector(network, pairs, []);

    public static DestinationConnector Connector(FakeNetwork network, string[] pairs, string[] networks)
    {
        var options = new HttpDestinationOptions { AllowNetworkRanges = networks.Length > 0 };
        foreach (var pair in pairs)
        {
            options.AllowedDestinations.Add(pair);
        }

        foreach (var range in networks)
        {
            options.AllowedNetworks.Add(range);
        }

        return new DestinationConnector(Options.Create(options), network, network);
    }

    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        var lookup = _lookups.AddOrUpdate(host, 1, (_, count) => count + 1) - 1;
        if (IPAddress.TryParse(host, out var address))
        {
            return Task.FromResult<IPAddress[]>([address]);
        }

        return dns.TryGetValue(host, out var answers) || dns.TryGetValue("*", out answers)
            ? Task.FromResult(answers[Math.Min(lookup, answers.Length - 1)].Select(IPAddress.Parse).ToArray())
            : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));
    }

    public Task<Stream> DialAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        Dialed.Enqueue($"{address}:{port}");

        // Nothing here speaks TLS: a dial that works breaks at the handshake, which is enough to see where it went.
        return Down.Contains(address.ToString())
            ? Task.FromException<Stream>(new SocketException((int)SocketError.ConnectionRefused))
            : Task.FromResult<Stream>(new MemoryStream());
    }
}
