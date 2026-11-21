using System.Net;
using System.Net.Sockets;

namespace Exvs2.Master.Registry;

/// <summary>What a server may publish as its public endpoint.</summary>
public static class EndpointRules
{
    /// <summary>Normalizes "host:port", "http://host:port/", "http://host:port/match" to "http://host:port".
    /// Null + reason when it is not a usable public base URL.</summary>
    public static string? Normalize(string? raw, bool allowPrivate, out string? problem)
    {
        problem = null;
        var s = (raw ?? "").Trim();
        if (s.Length == 0) { problem = "endpoint is required"; return null; }
        if (s.Length > 200) { problem = "endpoint is too long"; return null; }
        if (!s.Contains("://", StringComparison.Ordinal)) s = "http://" + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
        { problem = "endpoint must be an http(s) URL"; return null; }
        if (u.UserInfo.Length > 0 || u.Query.Length > 0 || u.Fragment.Length > 0) { problem = "endpoint must not have a user, query or fragment"; return null; }
        var path = u.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/match", StringComparison.OrdinalIgnoreCase)) path = path[..^"/match".Length];
        if (path.EndsWith("/status", StringComparison.OrdinalIgnoreCase)) path = path[..^"/status".Length];
        if (path.Length > 0) { problem = "endpoint must be the server's base URL (no path)"; return null; }
        var host = u.IdnHost;
        if (!allowPrivate && IsPrivateHost(host)) { problem = "endpoint must be a public address"; return null; }
        var port = u.IsDefaultPort ? "" : ":" + u.Port;
        var h = u.HostNameType == UriHostNameType.IPv6 ? "[" + host.Trim('[', ']') + "]" : host.ToLowerInvariant();
        return $"{u.Scheme}://{h}{port}";
    }

    public static bool IsPrivateHost(string host)
    {
        var h = host.Trim('[', ']');
        if (h.Equals("localhost", StringComparison.OrdinalIgnoreCase) || h.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || h.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || h.EndsWith(".lan", StringComparison.OrdinalIgnoreCase)
            || h.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) || !h.Contains('.') && !h.Contains(':'))
            return true;
        return IPAddress.TryParse(h, out var ip) && IsPrivate(ip);
    }

    /// <summary>Loopback, RFC 1918, CGNAT, link-local, ULA, multicast, unspecified and documentation ranges.</summary>
    public static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.None)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10 || b[0] == 127 || b[0] == 0 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] <= 127) || b[0] >= 224
                || (b[0] == 192 && b[1] == 0 && b[2] == 2) || (b[0] == 198 && b[1] == 51 && b[2] == 100) || (b[0] == 203 && b[1] == 0 && b[2] == 113)
                || (b[0] == 198 && (b[1] == 18 || b[1] == 19));
        }
        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6UniqueLocal
            || ip.GetAddressBytes() is [0x20, 0x01, 0x0d, 0xb8, ..];
    }
}
