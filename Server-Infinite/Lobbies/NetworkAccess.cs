using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace ServerInfinite.Lobbies;

/// <summary>exvs2-lobbies security hardening: who may reach which path (see SecurityConfigurations.AccessMode).</summary>
public enum AccessMode
{
    LanOnly,
    PublicMatchmaker,
    Open,
}

/// <summary>
/// exvs2-lobbies security hardening (2026-11-15): pure source-address policy, shared-secret comparison and
/// path classification. Used by Middlewares/SecurityGuardMiddleware; no ASP.NET types so it is unit-testable.
/// </summary>
public static class NetworkAccess
{
    public const string TagSecretHeader = "X-Tag-Secret";

    private static readonly IPNetwork[] LanNets =
    {
        IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"), IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("::1/128"), IPNetwork.Parse("fc00::/7"), IPNetwork.Parse("fe80::/10"),
    };

    public static AccessMode ParseMode(string? s)
    {
        var v = (s ?? "").Trim();
        if (v.Equals("PublicMatchmaker", StringComparison.OrdinalIgnoreCase) ||
            v.Equals("Public", StringComparison.OrdinalIgnoreCase)) return AccessMode.PublicMatchmaker;
        if (v.Equals("Open", StringComparison.OrdinalIgnoreCase)) return AccessMode.Open;
        return AccessMode.LanOnly;   // empty / unknown = the safe default
    }

    /// <summary>"100.64.0.0/10, 26.0.0.0/8" -> networks (invalid entries are skipped).</summary>
    public static IReadOnlyList<IPNetwork> ParseCidrs(string? spec)
    {
        var list = new List<IPNetwork>();
        foreach (var part in (spec ?? "").Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
            if (IPNetwork.TryParse(part.Trim(), out var net)) list.Add(net);
        return list;
    }

    public static IPAddress? Normalize(IPAddress? ip) =>
        ip is { IsIPv4MappedToIPv6: true } ? ip.MapToIPv4() : ip;

    public static bool IsLoopback(IPAddress? ip)
    {
        ip = Normalize(ip);
        return ip != null && IPAddress.IsLoopback(ip);
    }

    /// <summary>Loopback, RFC 1918, link-local and IPv6 ULA / link-local addresses, plus <paramref name="extra"/>.</summary>
    public static bool IsLan(IPAddress? ip, IReadOnlyList<IPNetwork>? extra = null)
    {
        ip = Normalize(ip);
        if (ip == null) return false;
        if (IPAddress.IsLoopback(ip)) return true;
        foreach (var n in LanNets)
            if (n.BaseAddress.AddressFamily == ip.AddressFamily && n.Contains(ip)) return true;
        if (extra != null)
            foreach (var n in extra)
                if (n.BaseAddress.AddressFamily == ip.AddressFamily && n.Contains(ip)) return true;
        return false;
    }

    /// <summary>Paths a cabinet / remote card server needs on the shared matchmaker.</summary>
    public static bool IsMatchPath(string? path) => Under(path, "/match") || Under(path, "/mms");

    public static bool IsTagPath(string? path) => Under(path, "/tag");

    /// <summary>[2026-11-22 tag keys] Key registration (GET /tag/keys/info, POST /tag/keys/register): needs no secret,
    /// has its own per-IP limit.</summary>
    public static bool IsTagKeysPath(string? path) => Under(path, "/tag/keys");

    /// <summary>Only POST /tag/keys/register uses the hourly registration bucket; listing and removing one's own keys
    /// (/tag/keys/mine, /tag/keys/revoke) only share the normal per-address /tag limit.</summary>
    public static bool IsTagKeysRegisterPath(string? path) => string.Equals((path ?? "").TrimEnd('/'), "/tag/keys/register", StringComparison.OrdinalIgnoreCase);

    /// <summary>[exvs2-lobbies 2026-11-16] The read-only global leaderboard page and its JSON (Leaderboard.PublicPage).</summary>
    public static bool IsLeaderboardPath(string? path) => Under(path, "/leaderboard");

    /// <summary>[exvs2-lobbies 2026-11-16] The read-only status reply (Status.PublicStatus). Exactly <c>/status</c> or
    /// <c>/status/</c>: sub-paths would reach the WebUI's index.html fallback, so they are not public.</summary>
    public static bool IsStatusPath(string? path) =>
        string.Equals(path, "/status", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(path, "/status/", StringComparison.OrdinalIgnoreCase);

    /// <summary>[exvs2-lobbies 2026-11-18] The read-only player list (PlayerList.PublicPlayerList). Exactly
    /// <c>/players</c> or <c>/players/</c>: sub-paths would reach the WebUI's index.html fallback, so they are not public.</summary>
    public static bool IsPlayersPath(string? path) =>
        string.Equals(path, "/players", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(path, "/players/", StringComparison.OrdinalIgnoreCase);

    /// <summary>[2026-11-20 federation] The signed peer API (Federation.Enabled). Every call but GET /fed/v1/descriptor
    /// must carry a valid peer signature; the source address plays no part in authentication.</summary>
    public static bool IsFederationPath(string? path) => Under(path, "/fed/v1");

    /// <summary>[2026-12-06 combined board] Exactly /fed/v1/board (signed by a master; Leaderboard.ShareWithMasters).</summary>
    public static bool IsBoardFeedPath(string? path) =>
        string.Equals(path, "/fed/v1/board", StringComparison.OrdinalIgnoreCase) || string.Equals(path, "/fed/v1/board/", StringComparison.OrdinalIgnoreCase);

    /// <summary>[2026-11-20 card sign-in] Exactly /hub/pass and /hub/pass-key (HubPass.Enabled).</summary>
    public static bool IsHubPassPath(string? path) =>
        string.Equals(path, "/hub/pass", StringComparison.OrdinalIgnoreCase) || string.Equals(path, "/hub/pass-key", StringComparison.OrdinalIgnoreCase);

    /// <summary>Exactly <c>/moderation/v1/check</c> or <c>/moderation/v1/check/</c>. The Client polls this for the ban banner.
    /// Other <c>/moderation</c> paths stay LAN-only (the operator page).</summary>
    public static bool IsModerationCheckPath(string? path) =>
        string.Equals(path, "/moderation/v1/check", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(path, "/moderation/v1/check/", StringComparison.OrdinalIgnoreCase);

    /// <summary>POST (or a missing method, for path-only callers) to the exact ban-check path.</summary>
    public static bool IsModerationCheckRequest(string? path, string? method) =>
        IsModerationCheckPath(path) &&
        (string.IsNullOrEmpty(method) || string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase));

    private static bool Under(string? path, string prefix)
    {
        if (string.IsNullOrEmpty(path)) return false;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        return path.Length == prefix.Length || path[prefix.Length] == '/';
    }

    /// <summary>Whether a request from <paramref name="ip"/> to <paramref name="path"/> may be served at all.</summary>
    public static bool IsAllowed(AccessMode mode, string? path, IPAddress? ip, IReadOnlyList<IPNetwork>? extra = null,
        bool publicLeaderboard = false, bool publicStatus = false, bool publicPlayerList = false, bool publicFederation = false, bool publicHubPass = false, bool publicBoardFeed = false,
        string? method = null)
    {
        if (mode == AccessMode.Open) return true;
        if (IsLan(ip, extra)) return true;
        return mode == AccessMode.PublicMatchmaker &&
               (IsMatchPath(path) || IsTagPath(path) || (publicLeaderboard && IsLeaderboardPath(path)) ||
                (publicStatus && IsStatusPath(path)) || (publicPlayerList && IsPlayersPath(path)) ||
                (publicFederation && IsFederationPath(path)) || (publicHubPass && IsHubPassPath(path)) ||
                (publicBoardFeed && IsBoardFeedPath(path)) || IsModerationCheckRequest(path, method));
    }

    /// <summary>
    /// /tag authorisation. With a configured secret every caller (LAN too) must present it.
    /// Without one, /tag is LAN-only (a lone all-in-one server keeps working; the internet gets nothing).
    /// </summary>
    public static bool TagAuthorized(string? configuredSecret, string? presented, IPAddress? ip, IReadOnlyList<IPNetwork>? extra = null)
    {
        if (string.IsNullOrEmpty(configuredSecret)) return IsLan(ip, extra);
        return SecretEquals(configuredSecret, presented);
    }

    /// <summary>Constant-time comparison (no early exit on the first differing byte).</summary>
    public static bool SecretEquals(string? expected, string? presented)
    {
        if (string.IsNullOrEmpty(expected) || presented == null) return false;
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(presented));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>Public IPv4 -> "a.b.x.x"; private / loopback kept; IPv6 public -> first two groups + "::x".</summary>
    public static string MaskIp(string? ip)
    {
        var s = (ip ?? "").Trim();
        if (s.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase)) s = s[7..];
        if (!IPAddress.TryParse(s, out var a)) return s;
        if (IsLan(a) || a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any)) return s;
        if (a.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = a.GetAddressBytes();
            return $"{b[0]}.{b[1]}.x.x";
        }
        var parts = a.ToString().Split(':');
        return parts.Length >= 2 ? $"{parts[0]}:{parts[1]}::x" : "x::x";
    }
}
