using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Exvs2.Master.Protocol;

namespace ServerInfinite.PlayerList;

/// <summary>
/// [exvs2-lobbies 2026-11-21] Coarse region from a connection's source IP (country → docs/REGIONS.md). The address
/// itself is never logged, returned, or written to disk: in-memory cache keys are a hash of the address bytes.
/// </summary>
public interface IGeoRegionLookup
{
    /// <summary>A region code (NA, EU, TWN, …) or "" when unknown, private, or no database is configured.</summary>
    string RegionOf(IPAddress? ip);
}

/// <summary>No database: Auto cannot be resolved (the player shows no chip, not the server's region).</summary>
public sealed class NullGeoRegionLookup : IGeoRegionLookup
{
    public static readonly NullGeoRegionLookup Instance = new();
    public string RegionOf(IPAddress? ip) => "";
}

/// <summary>In-memory map for tests (keys are IP strings, never persisted).</summary>
public sealed class MapGeoRegionLookup : IGeoRegionLookup
{
    private readonly Dictionary<string, string> _map;
    public int Calls;
    public MapGeoRegionLookup(IReadOnlyDictionary<string, string> map) =>
        _map = new Dictionary<string, string>(map, StringComparer.OrdinalIgnoreCase);
    public string RegionOf(IPAddress? ip)
    {
        Interlocked.Increment(ref Calls);
        if (ip is null || GeoRegion.Unusable(ip)) return "";
        return _map.TryGetValue(ip.ToString(), out var r) ? RegionCodes.Clean(r) is { Length: > 0 } c ? c : RegionCodes.FromCountry(r) : "";
    }
}

/// <summary>
/// Optional operator-supplied CIDR file (one "cidr,CC" or "cidr,REGION" line, # comments). Not a bundled GeoIP
/// database — see docs/REGIONS.md for license options (MaxMind GeoLite, DB-IP Lite, IP2Location LITE).
/// </summary>
public sealed class CidrFileGeoRegionLookup : IGeoRegionLookup
{
    private readonly List<(IPNetwork Net, string Region)> _rows;

    public CidrFileGeoRegionLookup(IEnumerable<(IPNetwork Net, string Region)> rows) =>
        _rows = rows.ToList();

    public static CidrFileGeoRegionLookup Load(string path)
    {
        var rows = new List<(IPNetwork, string)>();
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var p = line.Split(',', 2, StringSplitOptions.TrimEntries);
            if (p.Length != 2 || !IPNetwork.TryParse(p[0], out var net)) continue;
            var region = RegionCodes.Clean(p[1]) is { Length: > 0 } rc ? rc : RegionCodes.FromCountry(p[1]);
            if (region.Length > 0) rows.Add((net, region));
        }
        return new CidrFileGeoRegionLookup(rows);
    }

    public string RegionOf(IPAddress? ip)
    {
        if (ip is null || GeoRegion.Unusable(ip)) return "";
        foreach (var (net, region) in _rows)
            if (net.Contains(ip)) return region;
        return "";
    }
}

/// <summary>Caches <see cref="IGeoRegionLookup"/> results by a hash of the address, for about an hour.</summary>
public sealed class CachedGeoRegionLookup : IGeoRegionLookup
{
    public static readonly TimeSpan Ttl = TimeSpan.FromHours(1);
    private readonly IGeoRegionLookup _inner;
    private readonly ConcurrentDictionary<string, (string Region, long Until)> _cache = new();
    private readonly Func<DateTimeOffset> _now;
    public CachedGeoRegionLookup(IGeoRegionLookup inner, Func<DateTimeOffset>? now = null)
    {
        _inner = inner;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public string RegionOf(IPAddress? ip)
    {
        if (ip is null || GeoRegion.Unusable(ip)) return "";
        var key = GeoRegion.Hash(ip);
        var now = _now().ToUnixTimeSeconds();
        if (_cache.TryGetValue(key, out var hit) && hit.Until > now) return hit.Region;
        var region = _inner.RegionOf(ip);
        _cache[key] = (region, now + (long)Ttl.TotalSeconds);
        return region;
    }
}

public static class GeoRegion
{
    public static bool Unusable(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)
            || ip.Equals(IPAddress.None) || ip.Equals(IPAddress.IPv6None)
            || ip.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
            || IsPrivate(ip);
    }

    public static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
            return b[0] == 10 || b[0] == 127 || (b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127);
        // fe80::/10, fc00::/7
        return (b[0] == 0xfe && (b[1] & 0xc0) == 0x80) || (b[0] & 0xfe) == 0xfc;
    }

    /// <summary>SHA-256 of the address bytes, hex. Never the address itself.</summary>
    public static string Hash(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return Convert.ToHexString(SHA256.HashData(ip.GetAddressBytes()));
    }
}
