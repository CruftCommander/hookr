using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace HookR.Sinks.Http;

/// <summary>
/// What the HTTP sink may reach beyond public addresses, bound from <c>HookR:Http</c> (card P-12, ADR 0009). It lives in
/// the deployment's configuration only: no route reads or changes it. Validated at startup.
/// </summary>
public sealed class HttpDestinationOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "HookR:Http";

    private readonly List<(string Host, int Port)> _databases = [];

    /// <summary>
    /// Exact host and port pairs that may be on private addresses, such as <c>orders.internal:8443</c> or
    /// <c>[fd12::10]:8443</c>. The host is compared with the one in the URL, not with what it resolves to.
    /// </summary>
    public IList<string> AllowedDestinations { get; } = [];

    /// <summary>
    /// Ranges in CIDR form, such as <c>10.20.0.0/16</c>, that may be reached on any port. Startup fails if there is one
    /// and <see cref="AllowNetworkRanges"/> is not true.
    /// </summary>
    public IList<string> AllowedNetworks { get; } = [];

    /// <summary>Says that <see cref="AllowedNetworks"/> is meant: a range allows every service in it.</summary>
    public bool AllowNetworkRanges { get; set; }

    internal IReadOnlyList<(string Host, int Port)> Databases => _databases;

    /// <summary>
    /// Names a database HookR uses, so startup can refuse an entry that would let a delivery reach it. A method and not a
    /// setting: the host passes what it really connects to, never the connection string.
    /// </summary>
    /// <param name="server">The database's host name or address, with its port if it has one of its own.</param>
    /// <param name="defaultPort">The port when <paramref name="server"/> names none.</param>
    public void ProtectDatabase(string server, int defaultPort)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(server);
        _databases.Add(HostAndPort.Parse(server) ?? (HostAndPort.Normalize(server) ?? server, defaultPort));
    }
}

/// <summary>Reads <c>host:port</c> the way a URL would, so an entry and a URL compare equal exactly when they name the same place.</summary>
internal static class HostAndPort
{
    /// <summary>Reads one pair; null when it is not exactly a host and a port.</summary>
    public static (string Host, int Port)? Parse(string? text)
    {
        var colon = text?.LastIndexOf(':') ?? -1;
        if (colon <= 0
            || !int.TryParse(text.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > IPEndPoint.MaxPort)
        {
            return null;
        }

        // Without brackets, the end of an IPv6 address would be read as the port.
        var host = text![..colon];
        return host.Contains(':', StringComparison.Ordinal) && !(host.StartsWith('[') && host.EndsWith(']'))
            ? null
            : Normalize(host) is { } normalized ? (normalized, port) : null;
    }

    /// <summary>The host in lowercase ASCII, without brackets, as <see cref="Uri.IdnHost"/> gives it; null when it is not a host.</summary>
    public static string? Normalize(string host)
    {
        var bare = host.StartsWith('[') && host.EndsWith(']') ? host[1..^1] : host;
        return Uri.CheckHostName(bare) switch
        {
            UriHostNameType.IPv6 => IPAddress.Parse(bare).ToString(),
            UriHostNameType.Dns or UriHostNameType.IPv4 when Uri.TryCreate($"https://{bare}/", UriKind.Absolute, out var url) => url.IdnHost,
            _ => null,
        };
    }
}

/// <summary>
/// Refuses an allowlist that is malformed, or that covers HookR's own database or an address that is never reached (card
/// P-12). Comparing with the database can need a name lookup, so startup fails when there is something to compare and the
/// lookup fails.
/// </summary>
internal sealed class HttpDestinationOptionsValidator(IHostAddresses hostAddresses) : IValidateOptions<HttpDestinationOptions>
{
    private const string Destinations = HttpDestinationOptions.SectionName + ":" + nameof(HttpDestinationOptions.AllowedDestinations);
    private const string Networks = HttpDestinationOptions.SectionName + ":" + nameof(HttpDestinationOptions.AllowedNetworks);

    public ValidateOptionsResult Validate(string? name, HttpDestinationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (options.AllowedNetworks.Count > 0 && !options.AllowNetworkRanges)
        {
            failures.Add($"{Networks} needs {HttpDestinationOptions.SectionName}:{nameof(HttpDestinationOptions.AllowNetworkRanges)} to be true, because a range allows every service in it.");
        }

        if (options.AllowedDestinations.Count + options.AllowedNetworks.Count > 0 && options.Databases.Count == 0)
        {
            failures.Add($"{HttpDestinationOptions.SectionName} lists destinations, but the host did not say where its database is, so they can't be checked against it.");
        }

        failures.AddRange(options.AllowedDestinations.Select(entry => PairProblem(entry, options.Databases)).OfType<string>());
        failures.AddRange(options.AllowedNetworks.Select(entry => NetworkProblem(entry, options.Databases)).OfType<string>());
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private string? PairProblem(string entry, IReadOnlyList<(string Host, int Port)> databases)
    {
        if (HostAndPort.Parse(entry) is not { } pair)
        {
            return $"{Destinations}: '{entry}' is not a host and a port, such as orders.internal:8443.";
        }

        if (IPAddress.TryParse(pair.Host, out var address) && DestinationAddressPolicy.Classify(address) == AddressVerdict.Never)
        {
            return $"{Destinations}: '{entry}' is a metadata, link-local, or other address HookR never delivers to.";
        }

        foreach (var database in databases.Where(database => database.Port == pair.Port))
        {
            if (database.Host == pair.Host)
            {
                return $"{Destinations}: '{entry}' is HookR's own database.";
            }

            // The listed name may not exist yet, which is no reason to fail; the database's must.
            if (Resolve(database.Host) is not { } databaseAddresses)
            {
                return $"{Destinations}: '{entry}' can't be checked, because the database's host could not be looked up.";
            }

            if ((Resolve(pair.Host) ?? []).Intersect(databaseAddresses).Any())
            {
                return $"{Destinations}: '{entry}' is HookR's own database.";
            }
        }

        return null;
    }

    private string? NetworkProblem(string entry, IReadOnlyList<(string Host, int Port)> databases)
    {
        // TryParse drops the bits past the prefix, so 10.0.0.1/8 would silently allow 16 million addresses.
        if (!IPNetwork.TryParse(entry, out var network)
            || !IPAddress.TryParse(entry.AsSpan(0, entry.IndexOf('/', StringComparison.Ordinal)), out var first)
            || !first.Equals(network.BaseAddress))
        {
            return $"{Networks}: '{entry}' is not a range in CIDR form, such as 10.20.0.0/16, that starts at its first address.";
        }

        if (network.BaseAddress.IsIPv4MappedToIPv6)
        {
            return $"{Networks}: '{entry}' must be written as an IPv4 range.";
        }

        if (DestinationAddressPolicy.OverlapsNever(network))
        {
            return $"{Networks}: '{entry}' covers a metadata, link-local, or other address HookR never delivers to.";
        }

        foreach (var database in databases)
        {
            if (Resolve(database.Host) is not { } addresses)
            {
                return $"{Networks}: '{entry}' can't be checked, because the database's host could not be looked up.";
            }

            if (addresses.Any(network.Contains))
            {
                return $"{Networks}: '{entry}' covers HookR's own database.";
            }
        }

        return null;
    }

    // Options validation is synchronous, and this runs once, before the host serves anything.
    private IPAddress[]? Resolve(string host)
    {
        try
        {
            return [.. hostAddresses.ResolveAsync(host, CancellationToken.None).GetAwaiter().GetResult()
                .Select(address => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address)];
        }
        catch (SocketException)
        {
            return null;
        }
    }
}
