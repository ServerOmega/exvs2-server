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
/// Operator-supplied lookup file used for Auto region (DB-IP Country Lite, converted by
/// tools/update-dbip-geoip.py). Lines are <c>start-end,CC</c>, <c>cidr,CC</c>, or the same with a region code
/// already in the second column. # comments allowed. Ranges are searched in log time so a monthly full-world
/// file stays fast. See docs/REGIONS.md and NOTICE.
/// </summary>
public sealed class CidrFileGeoRegionLookup : IGeoRegionLookup
{
    public const string DefaultFileName = "geoip-regions.txt";

    private readonly IpRange[] _v4;
    private readonly IpRange[] _v6;

    public int Count => _v4.Length + _v6.Length;

    public CidrFileGeoRegionLookup(IEnumerable<(IPNetwork Net, string Region)> rows)
        : this(FromNetworks(rows)) { }

    private CidrFileGeoRegionLookup((List<IpRange> V4, List<IpRange> V6) built)
    {
        _v4 = Sort(built.V4);
        _v6 = Sort(built.V6);
    }

    /// <summary>
    /// Configured path if set, otherwise Data/geoip-regions.txt next to the server binary. Relative paths are
    /// resolved from <paramref name="baseDir"/> (the publish folder by default).
    /// </summary>
    public static string ResolvePath(string? configured, string? baseDir = null)
    {
        var root = baseDir ?? AppContext.BaseDirectory;
        var path = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine("Data", DefaultFileName)
            : configured.Trim();
        return Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(root, path));
    }

    public static CidrFileGeoRegionLookup Load(string path)
    {
        var v4 = new List<IpRange>(400_000);
        var v6 = new List<IpRange>(400_000);
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var p = line.Split(',', 2, StringSplitOptions.TrimEntries);
            if (p.Length != 2 || !TryBounds(p[0], out var start, out var end)) continue;
            var region = RegionCodes.Clean(p[1]) is { Length: > 0 } rc ? rc : RegionCodes.FromCountry(p[1]);
            if (region.Length == 0) continue;
            var family = start.AddressFamily;
            if (family != end.AddressFamily) continue;
            var a = GeoRegion.ToInt(start);
            var b = GeoRegion.ToInt(end);
            if (a > b) (a, b) = (b, a);
            (family == AddressFamily.InterNetwork ? v4 : v6).Add(new IpRange(a, b, region));
        }
        return new CidrFileGeoRegionLookup((v4, v6));
    }

    public string RegionOf(IPAddress? ip)
    {
        if (ip is null || GeoRegion.Unusable(ip)) return "";
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var table = ip.AddressFamily == AddressFamily.InterNetwork ? _v4 : _v6;
        return Search(table, GeoRegion.ToInt(ip));
    }

    private static UInt128 HostMask(int hostBits, int width)
    {
        if (hostBits <= 0) return 0;
        if (hostBits >= width) return width >= 128 ? UInt128.MaxValue : ((UInt128)1 << width) - 1;
        return ((UInt128)1 << hostBits) - 1;
    }

    private static (List<IpRange> V4, List<IpRange> V6) FromNetworks(IEnumerable<(IPNetwork Net, string Region)> rows)
    {
        var v4 = new List<IpRange>();
        var v6 = new List<IpRange>();
        foreach (var (net, region) in rows)
        {
            var r = RegionCodes.Clean(region);
            if (r.Length == 0) continue;
            var start = net.BaseAddress;
            if (start.IsIPv4MappedToIPv6) start = start.MapToIPv4();
            var width = start.GetAddressBytes().Length * 8;
            var a = GeoRegion.ToInt(start);
            var b = a | HostMask(width - net.PrefixLength, width);
            (start.AddressFamily == AddressFamily.InterNetwork ? v4 : v6).Add(new IpRange(a, b, r));
        }
        return (v4, v6);
    }

    private static bool TryBounds(string token, out IPAddress start, out IPAddress end)
    {
        start = end = IPAddress.None;
        if (IPNetwork.TryParse(token, out var net))
        {
            start = net.BaseAddress;
            if (start.IsIPv4MappedToIPv6) start = start.MapToIPv4();
            var width = start.GetAddressBytes().Length * 8;
            var a = GeoRegion.ToInt(start);
            var b = a | HostMask(width - net.PrefixLength, width);
            end = GeoRegion.FromInt(b, start.AddressFamily);
            return true;
        }
        var dash = token.LastIndexOf('-');
        if (dash <= 0) return false;
        return IPAddress.TryParse(token[..dash].Trim(), out start!)
            && IPAddress.TryParse(token[(dash + 1)..].Trim(), out end!);
    }

    private static IpRange[] Sort(List<IpRange> rows)
    {
        rows.Sort((x, y) => x.Start.CompareTo(y.Start));
        return rows.ToArray();
    }

    private static string Search(IpRange[] rows, UInt128 key)
    {
        var lo = 0;
        var hi = rows.Length - 1;
        var at = -1;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (rows[mid].Start <= key) { at = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return at >= 0 && key <= rows[at].End ? rows[at].Region : "";
    }

    private readonly struct IpRange
    {
        public readonly UInt128 Start, End;
        public readonly string Region;
        public IpRange(UInt128 start, UInt128 end, string region)
        {
            Start = start;
            End = end;
            Region = region;
        }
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

    /// <summary>Address as an unsigned integer (IPv4 in 32 bits, IPv6 in 128). For lookup tables only.</summary>
    public static UInt128 ToInt(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        UInt128 v = 0;
        foreach (var t in b) v = (v << 8) | t;
        return v;
    }

    public static IPAddress FromInt(UInt128 value, AddressFamily family)
    {
        if (family == AddressFamily.InterNetwork)
        {
            var n = (uint)value;
            return new IPAddress(new[] { (byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n });
        }
        var bytes = new byte[16];
        for (var i = 15; i >= 0; i--)
        {
            bytes[i] = (byte)value;
            value >>= 8;
        }
        return new IPAddress(bytes);
    }
}
