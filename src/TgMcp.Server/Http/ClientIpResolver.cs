using System.Net;

namespace TgMcp.Server.Http;

/// <summary>
/// The client address for rate limiting. X-Forwarded-For is honoured only when the TCP peer is a trusted proxy
/// (TGMCP_TrustedProxies); the client is then the right-most address in the header that is not itself a trusted proxy.
/// </summary>
public sealed class ClientIpResolver
{
    private readonly IReadOnlyList<IPNetwork> _trusted;

    /// <summary>Creates a resolver from a comma-separated list of IPs and CIDR networks.</summary>
    public ClientIpResolver(string? trustedProxies) => _trusted = Parse(trustedProxies);

    /// <summary>The trusted proxy networks.</summary>
    public IReadOnlyList<IPNetwork> Trusted => _trusted;

    /// <summary>Parses the list; throws <see cref="FormatException"/> on an invalid entry.</summary>
    public static IReadOnlyList<IPNetwork> Parse(string? list)
    {
        var result = new List<IPNetwork>();
        if (string.IsNullOrWhiteSpace(list)) return result;
        foreach (var raw in list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (IPNetwork.TryParse(raw, out var net)) result.Add(net);
            else if (IPAddress.TryParse(raw, out var ip)) result.Add(new IPNetwork(Normalize(ip), Normalize(ip).GetAddressBytes().Length * 8));
            else throw new FormatException($"TGMCP_TrustedProxies: '{raw}' is not an IP address or CIDR network");
        }
        return result;
    }

    /// <summary>The client address for a request from <paramref name="peer"/> with the given X-Forwarded-For values.</summary>
    public string Resolve(IPAddress? peer, IEnumerable<string?> forwardedFor)
    {
        ArgumentNullException.ThrowIfNull(forwardedFor);
        if (peer is null) return "unknown";
        var current = Normalize(peer);
        if (!IsTrusted(current)) return current.ToString();
        var hops = forwardedFor
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .SelectMany(v => v!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToList();
        for (var i = hops.Count - 1; i >= 0; i--)
        {
            if (!IPAddress.TryParse(hops[i], out var hop)) return current.ToString(); // garbage: stop at the last address we trust
            current = Normalize(hop);
            if (!IsTrusted(current)) return current.ToString();
        }
        return current.ToString();
    }

    /// <summary>True if <paramref name="peer"/> is a configured reverse proxy (its X-Forwarded-* headers may be used).</summary>
    public bool IsTrustedProxy(IPAddress peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        return IsTrusted(Normalize(peer));
    }

    private bool IsTrusted(IPAddress ip) => _trusted.Any(n => n.Contains(ip));

    private static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
}
