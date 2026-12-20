// [master host player list] On the server that hosts the master server, the operator Players page lists every online player
// on this server and on every federated server. Each server answers the signed peer call POST /fed/v1/operator-players with
// its own operator player rows (no IP addresses). A server that does not host the master keeps listing its own players only.
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Operator;

public static class MasterHostRole
{
    /// <summary>True when the operator Players page should include the federated servers' players.</summary>
    public static bool ShowsAllPlayers(CardServerConfig cfg)
    {
        if (cfg.MasterServer.ShowAllPlayers is { } forced) return forced && cfg.Federation.Enabled;
        if (!cfg.Federation.Enabled || !cfg.MasterServer.Enabled) return false;
        var mine = Hosts(cfg.Federation.PublicUrl).Concat(Hosts(cfg.MasterServer.PublicEndpoint)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (mine.Count == 0) return false;
        foreach (var url in MasterUrls(cfg.MasterServer))
        {
            foreach (var h in Hosts(url))
            {
                if (IsLoopback(h) || mine.Contains(h)) return true;
                // both sides name this machine by one of its own addresses
                if (LocalAddresses().Contains(h) && mine.Any(LocalAddresses().Contains)) return true;
            }
        }
        return false;
    }

    private static IEnumerable<string> MasterUrls(MasterServerConfigurations m)
    {
        if (!string.IsNullOrWhiteSpace(m.Url)) yield return m.Url;
        foreach (var u in m.Urls ?? new List<string>()) if (!string.IsNullOrWhiteSpace(u)) yield return u;
    }

    private static IEnumerable<string> Hosts(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) yield break;
        var s = url.Trim();
        if (!s.Contains("://", StringComparison.Ordinal)) s = "http://" + s;
        if (Uri.TryCreate(s, UriKind.Absolute, out var u) && u.Host.Length > 0) yield return Normalize(u.Host);
    }

    private static string Normalize(string host)
    {
        host = host.Trim('[', ']');
        if (IPAddress.TryParse(host, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            return ip.ToString();
        }
        return host.TrimEnd('.').ToLowerInvariant();
    }

    private static bool IsLoopback(string h) => h == "localhost" || (IPAddress.TryParse(h, out var ip) && IPAddress.IsLoopback(ip));

    private static HashSet<string>? _local;
    private static HashSet<string> LocalAddresses()
    {
        if (_local is not null) return _local;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var ip in Dns.GetHostAddresses(Dns.GetHostName()))
                set.Add(Normalize((ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString()));
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ArgumentException) { }
        _local = set;
        return set;
    }
}

/// <summary>Asks every federated peer for its online players and keeps the answers for a few seconds.</summary>
public sealed class FederatedOperatorPlayers
{
    public const int CacheSeconds = 5;
    public const int MaxRowsPerPeer = 2000;
    private readonly Federation.FederationNode _node;
    private readonly Func<CardServerConfig> _cfg;
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private List<PeerPlayers> _cached = new();
    private DateTime _cachedAt = DateTime.MinValue;

    public sealed record PeerPlayers(string ServerId, string ServerName, bool Ok, string? Error, List<OperatorPlayerList.Row> Rows);

    public FederatedOperatorPlayers(Federation.FederationNode node, OperatorPlayerList local, Func<CardServerConfig> cfg)
    {
        _node = node;
        _cfg = cfg;
        node.OperatorPlayersAnswer = () => Answer(local, node);
    }

    public bool Enabled => MasterHostRole.ShowsAllPlayers(_cfg());

    /// <summary>This server's own online players, for a peer that hosts the master. No IP addresses are sent.</summary>
    public static JsonObject Answer(OperatorPlayerList local, Federation.FederationNode node)
    {
        var snap = local.Get();
        var a = new JsonArray();
        foreach (var r in snap.Rows.Take(MaxRowsPerPeer))
        {
            a.Add(new JsonObject
            {
                ["pilotId"] = r.PilotId, ["name"] = r.Name, ["state"] = r.State, ["mode"] = r.Mode, ["region"] = r.Region,
                ["level"] = r.Level, ["classId"] = r.ClassId, ["grade"] = r.Grade, ["clientVersion"] = r.ClientVersion,
                ["gameVersion"] = r.GameVersion, ["hookKey"] = r.HookKey, ["connection"] = r.Connection, ["activity"] = r.Activity,
                ["onlineSeconds"] = Math.Round(r.OnlineSeconds), ["inRoom"] = r.InRoom, ["vpn"] = r.Vpn,
            });
            // [2026-12-20 standing player list tags] only sent when there is a tag
            if (r.Ipv6 == false) a[^1]!["ipv6"] = false;
            if (r.PortStatus is "closed" or "changed") a[^1]!["portStatus"] = r.PortStatus;
        }
        return new JsonObject { ["serverId"] = node.SelfId, ["name"] = node.SelfName, ["players"] = a };
    }

    public async Task<List<PeerPlayers>> GetAsync(CancellationToken ct = default)
    {
        if (DateTime.UtcNow - _cachedAt < TimeSpan.FromSeconds(CacheSeconds)) return _cached;
        await _refresh.WaitAsync(ct);
        try
        {
            if (DateTime.UtcNow - _cachedAt < TimeSpan.FromSeconds(CacheSeconds)) return _cached;
            var peers = _node.Peers.Where(p => p.Enabled && p.Url.Length > 0).ToList();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            var results = await Task.WhenAll(peers.Select(p => AskAsync(p, timeout.Token)));
            _cached = results.OrderBy(r => r.ServerName, StringComparer.OrdinalIgnoreCase).ToList();
            _cachedAt = DateTime.UtcNow;
            return _cached;
        }
        finally { _refresh.Release(); }
    }

    private async Task<PeerPlayers> AskAsync(Federation.FedPeer p, CancellationToken ct)
    {
        var name = _node.NameOf(p.ServerId) ?? (p.Name.Length > 0 ? p.Name : p.ServerId);
        try
        {
            var (ok, body, err) = await _node.CallPeerAsync(p.ServerId, "/operator-players", new JsonObject(), ct);
            if (!ok || body is not JsonObject o)
            {
                var why = (string?)(body as JsonObject)?["error"] ?? err ?? "no answer";
                if (why == "not found") why = "this server's version does not share its player list yet";
                return new PeerPlayers(p.ServerId, name, false, why, new());
            }
            return new PeerPlayers(p.ServerId, name, true, null, Parse(o, p.ServerId, name));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or System.Text.Json.JsonException)
        {
            return new PeerPlayers(p.ServerId, name, false, "no answer", new());
        }
    }

    public static List<OperatorPlayerList.Row> Parse(JsonObject o, string serverId, string serverName)
    {
        var rows = new List<OperatorPlayerList.Row>();
        if (o["players"] is not JsonArray a) return rows;
        foreach (var item in a.Take(MaxRowsPerPeer))
        {
            if (item is not JsonObject p) continue;
            var pilot = U(p["pilotId"]);
            if (pilot == 0) continue;
            var state = S(p["state"]);
            if (state is not ("battle" or "room" or "searching" or "idle")) state = "idle";
            rows.Add(new OperatorPlayerList.Row(pilot, Clean(S(p["name"]), 64), state, Clean(S(p["mode"]), 40) is { Length: > 0 } m ? m : null,
                Clean(S(p["region"]), 16), U(p["level"]), U(p["classId"]), U(p["grade"]), Clean(S(p["clientVersion"]), 40),
                Clean(S(p["gameVersion"]), 40), Clean(S(p["hookKey"]), 64), Clean(S(p["connection"]), 16),
                Clean(S(p["activity"]), 32) is { Length: > 0 } act ? act : null, Math.Max(0, D(p["onlineSeconds"])), "",
                p["inRoom"] is JsonValue v && v.TryGetValue<bool>(out var ir) && ir, serverId, serverName, true,
                p["vpn"] is JsonValue vp && vp.TryGetValue<bool>(out var vpn) && vpn,
                Ipv6: p["ipv6"] is JsonValue v6 && v6.TryGetValue<bool>(out var v6b) && !v6b ? false : null,
                PortStatus: S(p["portStatus"]) is "closed" or "changed" ? S(p["portStatus"]) : null));
        }
        return rows;
    }

    private static string S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    private static uint U(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var l) && l > 0 && l <= uint.MaxValue ? (uint)l : 0;
    private static double D(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : 0;
    private static string Clean(string s, int max)
    {
        s = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return s.Length <= max ? s : s[..max];
    }
}
