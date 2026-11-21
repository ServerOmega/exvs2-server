using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using ServerInfinite.Models.Config;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.LmRelay;

/// <summary>
/// [exvs2-lobbies 2026-11-18] WebUI server browser: probes each configured matchmaker's public GET /status from this
/// card server (the same reply and ping buckets the launcher's server browser uses) and returns rows without hosts or
/// IPs. Probes run in parallel at most once per ProbeSeconds; the matchmaker's own cacheSeconds is honoured too.
/// </summary>
public sealed class ServerBrowserService
{
    public const int ExcellentMs = 50, GoodMs = 100, FairMs = 180;

    public sealed record Target(string Name, Uri? StatusUri, bool InUse, string Region = "", bool Listed = false);

    private readonly HttpClient _http;
    private ServerBrowserConfigurations _cfg;
    private volatile IReadOnlyList<Target> _targets;
    private readonly Func<DateTime> _utcNow;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ServerBrowserResponse? _cached;
    private DateTime _cachedAt;
    private TimeSpan _hold;
    private int _version; // bumped by Reload: a probe round that started on the old list isn't cached

    public ServerBrowserService(HttpClient http, ServerBrowserConfigurations cfg, string? configuredMatchUrl, Func<DateTime>? utcNow = null)
    {
        _http = http;
        _cfg = cfg;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _targets = BuildTargets(cfg, configuredMatchUrl);
        _hold = TimeSpan.FromSeconds(Math.Max(5, cfg.ProbeSeconds));
    }

    public IReadOnlyList<Target> Targets => _targets;

    /// <summary>The operator changed the list (Settings): rebuild the targets and probe again on the next request.</summary>
    public void Reload(ServerBrowserConfigurations cfg, string? configuredMatchUrl)
    {
        _cfg = cfg;
        _targets = BuildTargets(cfg, configuredMatchUrl);
        Interlocked.Increment(ref _version);
        _cached = null;
    }

    /// <summary>Configured servers plus (optionally) the one OnlineMatching.MatchUrl points at. "InUse" = same host+port.</summary>
    public static IReadOnlyList<Target> BuildTargets(ServerBrowserConfigurations cfg, string? matchUrl)
    {
        var inUse = StatusUri(matchUrl);
        var list = new List<Target>();
        foreach (var s in cfg.Servers ?? new())
        {
            var name = (s.Name ?? "").Trim();
            if (name.Length == 0 || list.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
            var uri = StatusUri(s.Url);
            list.Add(new Target(name.Length > 60 ? name[..60] : name, uri, uri is not null && inUse is not null && SameEndpoint(uri, inUse), (s.Region ?? "").Trim(), true));
        }
        if (cfg.IncludeConfiguredMatchmaker && inUse is not null && !list.Any(t => t.InUse))
            list.Insert(0, new Target("This server's matchmaker", inUse, true));
        return list;
    }

    /// <summary>http(s)://host[:port][/match|/status|/players] → http(s)://host:port/<paramref name="path"/>.
    /// <paramref name="path"/> must be a single segment such as /status or /players (set by this server, never from the browser).</summary>
    public static Uri? EndpointUri(string? url, string path)
    {
        var u = (url ?? "").Trim();
        if (u.Length == 0) return null;
        if (!u.Contains("://", StringComparison.Ordinal)) u = "http://" + u;
        if (!Uri.TryCreate(u, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || string.IsNullOrEmpty(uri.Host))
            return null;
        var p = (path ?? "").Trim();
        if (p.Length == 0 || p[0] != '/' || p.Length > 32 || p.Count(c => c == '/') != 1 || p.IndexOfAny(['?', '#', '\\', ' ']) >= 0)
            return null;
        return new UriBuilder(uri.Scheme, uri.Host, uri.Port, p).Uri;
    }

    /// <summary>http(s)://host[:port][/match|/status] → http(s)://host:port/status. Null if blank or not http(s).</summary>
    public static Uri? StatusUri(string? url) => EndpointUri(url, "/status");

    public static Uri? PlayersUri(string? url) => EndpointUri(url, "/players");

    private static bool SameEndpoint(Uri a, Uri b) =>
        a.Port == b.Port && string.Equals(a.Host.Trim('[', ']'), b.Host.Trim('[', ']'), StringComparison.OrdinalIgnoreCase);

    public async Task<ServerBrowserResponse> GetAsync(CancellationToken ct)
    {
        if (_cached is not null && _utcNow() - _cachedAt < _hold) return _cached;
        await _gate.WaitAsync(ct);
        try
        {
            if (_cached is not null && _utcNow() - _cachedAt < _hold) return _cached;
            var version = Volatile.Read(ref _version);
            var rows = await Task.WhenAll(_targets.Select(t => ProbeAsync(t, ct)));
            var maxCache = rows.Select(r => r.cacheSeconds).DefaultIfEmpty(0).Max();
            _hold = TimeSpan.FromSeconds(Math.Max(Math.Max(5, _cfg.ProbeSeconds), maxCache));
            _cached = new ServerBrowserResponse
            {
                Success = true, Status = "Ok", RefreshSeconds = (int)_hold.TotalSeconds, UpdatedUtc = _utcNow(),
                Servers = rows.Select(r => r.item).ToList(),
            };
            _cachedAt = _utcNow();
            var result = _cached;
            if (version != Volatile.Read(ref _version)) _cached = null; // the list changed while probing
            return result;
        }
        finally { _gate.Release(); }
    }

    private async Task<(ServerBrowserItem item, int cacheSeconds)> ProbeAsync(Target t, CancellationToken ct)
    {
        var region = t.Region.Length > 0 ? RegionFromCode(t.Region) : Region(t.Name);
        var item = new ServerBrowserItem { Name = t.Name, RegionCode = region.code, RegionLabel = region.label, InUse = t.InUse, Listed = t.Listed };
        if (t.StatusUri is null) { item.Reachability = "NoAddress"; return (item, 0); }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Math.Clamp(_cfg.ProbeTimeoutMs, 500, 15000));
        var sw = Stopwatch.StartNew();
        try
        {
            using var res = await _http.GetAsync(t.StatusUri, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            sw.Stop();
            item.PingMs = (int)Math.Min(int.MaxValue, sw.ElapsedMilliseconds);
            item.SignalBars = Bars(item.PingMs);
            item.Reachability = "Online";
            if ((int)res.StatusCode == 429) { item.RateLimited = true; item.Reachability = "Unknown"; return (item, 0); }
            if (!res.IsSuccessStatusCode) { item.Reachability = "Unknown"; return (item, 0); }
            var body = await res.Content.ReadAsStringAsync(cts.Token);
            var cache = ApplyStatus(item, body);
            if (cache is null) item.Reachability = "Unknown";
            return (item, cache ?? 0);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            item.Reachability = "Offline";
            return (item, 0);
        }
    }

    /// <summary>Copies a /status reply into the row. Null when the body isn't one (older server, a web page).</summary>
    public static int? ApplyStatus(ServerBrowserItem item, string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 64 * 1024) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            if (Int(r, "online") is not int online || Int(r, "searching") is not int searching || Int(r, "inMatch") is not int inMatch) return null;
            item.Online = online; item.Searching = searching; item.InMatch = inMatch; item.Matches = Int(r, "matches");
            item.Version = ServerInfinite.Matchmaking.BuildInfo.CleanVersion(Str(r, "version")); item.Service = Str(r, "service");
            if (r.TryGetProperty("updatedAt", out var u) && u.ValueKind == JsonValueKind.String && DateTime.TryParse(u.GetString(),
                    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at))
                item.UpdatedAt = DateTime.SpecifyKind(at, DateTimeKind.Utc);
            return Math.Clamp(Int(r, "cacheSeconds") ?? 0, 0, 300);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Copies a /players reply into a web DTO. Null when the body isn't one. Forbidden identifier fields are dropped.</summary>
    public static WebUIInfinite.Shared.Dto.PlayerList.PlayerListResponse? ApplyPlayers(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 256 * 1024) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            if (Int(r, "online") is not int online || Int(r, "searching") is not int searching || Int(r, "inMatch") is not int inMatch)
                return null;
            if (!r.TryGetProperty("players", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
            var list = new List<WebUIInfinite.Shared.Dto.PlayerList.PlayerListRowDto>();
            foreach (var p in arr.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Object) continue;
                var state = Str(p, "state") ?? "";
                if (state is not ("idle" or "searching" or "inMatch")) state = "idle";
                var conn = Str(p, "connection") ?? "unknown";
                if (conn is not ("wired" or "wifi" or "unknown")) conn = "unknown";
                var quality = Str(p, "quality") ?? "unknown";
                if (quality is not ("stable" or "unstable" or "unknown")) quality = "unknown";
                var name = Str(p, "name");
                if (name is { Length: > 32 }) name = name[..32];
                var mode = Str(p, "mode");
                if (mode is { Length: > 40 }) mode = mode[..40];
                var classId = (uint)Math.Clamp(Int(p, "classId") ?? 0, 0, 4);
                list.Add(new WebUIInfinite.Shared.Dto.PlayerList.PlayerListRowDto
                {
                    Name = name, State = state, Mode = mode, Connection = conn, Quality = quality, ClassId = classId,
                    // [2026-11-19] missing on older matchmakers / card servers → "unknown"
                    ClientVersion = ServerInfinite.Matchmaking.BuildInfo.CleanVersion(Str(p, "clientVersion")) ?? "unknown",
                    GameVersion = ServerInfinite.Matchmaking.BuildInfo.CleanVersion(Str(p, "gameVersion")) ?? "unknown",
                    // [2026-11-19 flair] numbers only; missing or out of range → 0 (blank)
                    Grade = classId > 0 ? ServerInfinite.Matchmaking.PresenceFlair.Grade(Int(p, "grade") ?? 0) : 0,
                    FavMsId = ServerInfinite.Matchmaking.PresenceFlair.MsId(Int(p, "favMsId") ?? 0),
                    BadgeId = ServerInfinite.Matchmaking.PresenceFlair.BadgeId(Int(p, "badgeId") ?? 0),
                });
                if (list.Count >= 200) break;
            }
            DateTime? at = null;
            if (r.TryGetProperty("updatedAt", out var u) && u.ValueKind == JsonValueKind.String && DateTime.TryParse(u.GetString(),
                    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
                at = DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
            return new WebUIInfinite.Shared.Dto.PlayerList.PlayerListResponse
            {
                Success = true, Status = "Ok",
                Online = online, Searching = searching, InMatch = inMatch, Matches = Int(r, "matches"),
                Truncated = r.TryGetProperty("truncated", out var tr) && tr.ValueKind == JsonValueKind.True,
                UpdatedAt = at, Players = list,
            };
        }
        catch (JsonException) { return null; }
    }

    private static int? Int(JsonElement r, string name) =>
        r.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v) ? Math.Max(0, v) : null;

    private static string? Str(JsonElement r, string name)
    {
        if (!r.TryGetProperty(name, out var p) || p.ValueKind != JsonValueKind.String) return null;
        var s = (p.GetString() ?? "").Trim();
        return s.Length == 0 ? null : s.Length > 40 ? s[..40] : s;
    }

    public static int Bars(int? ms) => ms switch
    {
        null => 0,
        <= ExcellentMs => 4,
        <= GoodMs => 3,
        <= FairMs => 2,
        _ => 1,
    };

    /// <summary>Region badge from the server's name (same rules as the launcher's ServerRegion.Infer; no geo-IP).</summary>
    public static (string code, string label) Region(string? name)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0) return ("\u2014", "Unknown");
        if (Has(n, "LOS ANGELES", "SOCAL", "US-WEST", "US WEST", "NA-WEST", "NA WEST") || Token(n, "LA")) return ("LA", "Los Angeles");
        if (Has(n, "EUROPE", "EU-WEST", "EU WEST") || Token(n, "EU") || Token(n, "EUW") || Token(n, "EUE")) return ("EU", "Europe");
        if (Has(n, "JAPAN", "TOKYO", "OSAKA") || Token(n, "JP")) return ("JP", "Japan");
        if (Has(n, "NORTH AMERICA", "US-EAST", "US EAST", "NA-EAST", "NA EAST", "AMERICA") || Token(n, "NA") || Token(n, "US") || Token(n, "USA"))
            return ("NA", "North America");
        if (Has(n, "SINGAPORE", "SOUTHEAST ASIA", "SOUTH EAST ASIA") || Token(n, "SG") || Token(n, "SEA")) return ("SEA", "Southeast Asia");
        if (Has(n, "AUSTRALIA", "OCEANIA", "SYDNEY") || Token(n, "AU") || Token(n, "OC")) return ("AU", "Australia");
        if (Has(n, "LOCAL", "INTRANET") || Token(n, "LAN") || Token(n, "HOME") || Token(n, "PRIVATE")) return ("LAN", "Local network");
        return ("\u2014", "Unknown");
    }

    public static readonly (string code, string label)[] KnownRegions =
    {
        ("LA", "Los Angeles"), ("NA", "North America"), ("EU", "Europe"), ("JP", "Japan"), ("SEA", "Southeast Asia"), ("AU", "Australia"), ("LAN", "Local network"),
    };

    /// <summary>[2026-11-19] Region the operator set: a known code gets its label; other text is shown as it is.</summary>
    public static (string code, string label) RegionFromCode(string? region)
    {
        var r = (region ?? "").Trim();
        if (r.Length == 0) return ("\u2014", "Unknown");
        foreach (var k in KnownRegions)
            if (k.code.Equals(r, StringComparison.OrdinalIgnoreCase) || k.label.Equals(r, StringComparison.OrdinalIgnoreCase)) return k;
        return (r.Length > 8 ? r[..8] : r, r);
    }

    private static bool Has(string name, params string[] needles)
    {
        var u = name.ToUpperInvariant();
        return needles.Any(x => u.Contains(x, StringComparison.Ordinal));
    }

    private static bool Token(string name, string token) =>
        Regex.Split(name, @"[\s/\-()\[\]{},:]+", RegexOptions.CultureInvariant).Any(p => p.Equals(token, StringComparison.OrdinalIgnoreCase));
}
