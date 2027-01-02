using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace HookR.Sinks.Http;

/// <summary>Looks up a host's addresses. A port, so tests can decide what DNS answers.</summary>
internal interface IHostAddresses
{
    /// <summary>Every address of <paramref name="host"/>; the address itself when it is one.</summary>
    /// <exception cref="SocketException">The host has no address, or the lookup failed.</exception>
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken);
}

/// <summary>The operating system's resolver.</summary>
internal sealed class SystemHostAddresses : IHostAddresses
{
    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) =>
        IPAddress.TryParse(host, out var address) ? Task.FromResult<IPAddress[]>([address]) : Dns.GetHostAddressesAsync(host, cancellationToken);
}

/// <summary>Opens the plain connection to one checked address. Its own type, so a test can see which address was dialed.</summary>
internal interface IAddressDialer
{
    Task<Stream> DialAsync(IPAddress address, int port, CancellationToken cancellationToken);
}

/// <summary>A TCP connection.</summary>
internal sealed class TcpDialer : IAddressDialer
{
    public async Task<Stream> DialAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

/// <summary>The destination's address is one HookR may not connect to. It names no address, so none reaches a log.</summary>
internal sealed class BlockedAddressException() : Exception("The destination resolves to an address that HookR may not connect to.");

/// <summary>
/// The address check behind every HTTP connection (card P-12, ADR 0009). It looks the host up once, checks every answer,
/// and connects only to the addresses it checked, so a DNS answer that changes afterwards changes nothing.
/// </summary>
internal sealed class DestinationConnector(IOptions<HttpDestinationOptions> options, IHostAddresses hostAddresses, IAddressDialer dialer)
{
    // Startup validation has run by now, so every entry parses.
    private readonly Lazy<DestinationAddressPolicy> _policy = new(() => new DestinationAddressPolicy(
        options.Value.AllowedDestinations.Select(entry => HostAndPort.Parse(entry)!.Value),
        options.Value.AllowedNetworks.Select(entry => IPNetwork.Parse(entry))));

    /// <summary>The addresses a request may connect to; null when any of the host's addresses is blocked.</summary>
    /// <param name="host">The host in a URL.</param>
    /// <param name="port">The port in the URL.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <exception cref="SocketException">The lookup failed.</exception>
    public async Task<IReadOnlyList<IPAddress>?> ResolveAllowedAsync(string host, int port, CancellationToken cancellationToken)
    {
        var name = HostAndPort.Normalize(host);
        if (name is null)
        {
            return null;
        }

        var addresses = await hostAddresses.ResolveAsync(name, cancellationToken).ConfigureAwait(false);
        return _policy.Value.Allows(name, port, addresses) ? addresses : null;
    }

    /// <summary>The connection hook for <see cref="SocketsHttpHandler.ConnectCallback"/>. TLS starts after it returns.</summary>
    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var (host, port) = (context.DnsEndPoint.Host, context.DnsEndPoint.Port);
        var addresses = await ResolveAllowedAsync(host, port, cancellationToken).ConfigureAwait(false) ?? throw new BlockedAddressException();
        for (var i = 0; ; i++)
        {
            try
            {
                return await dialer.DialAsync(addresses[i], port, cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException) when (i < addresses.Count - 1)
            {
                // The next checked address may answer.
            }
        }
    }
}
