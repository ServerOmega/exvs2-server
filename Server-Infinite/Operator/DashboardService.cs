using System.Net.NetworkInformation;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Operator;

/// <summary>
/// [2026-12-17 dashboard] Numbers and red/green checks for the operator dashboard. Built only when an operator opens the
/// dashboard, cached for 5 s. Matches per hour comes from a small sampler (one status read a minute on a timer).
/// </summary>
public sealed class DashboardService : IDisposable
{
    private readonly Matchmaker _mm;
    private readonly OperatorPlayerList _players;
    private readonly LogManager _logs;
    private readonly UpdateStatusService _updates;
    private readonly CardServerConfig _cfg;
    private readonly Func<JsonObject?>? _fedStatus;
    private readonly Func<int>? _customRooms;
    private readonly Func<(bool Enabled, string Phase, string? LastError)>? _master;
    private readonly DateTime _started = DateTime.UtcNow;
    private readonly object _gate = new();
    private readonly List<(DateTime Utc, int Matches)> _samples = new();
    private readonly System.Threading.Timer? _sampler;
    private WebUIInfinite.Shared.Dto.Response.DashboardView? _cached;
    private DateTime _cachedAt;
    private int _lastMatches = -1;
    private int _matchesDone;

    public DashboardService(Matchmaker mm, OperatorPlayerList players, LogManager logs, UpdateStatusService updates, IOptions<CardServerConfig> cfg,
        Func<JsonObject?>? fedStatus = null, Func<int>? customRooms = null, bool startTimer = true,
        Func<(bool Enabled, string Phase, string? LastError)>? master = null)
    {
        _master = master;
        _mm = mm; _players = players; _logs = logs; _updates = updates; _cfg = cfg.Value; _fedStatus = fedStatus; _customRooms = customRooms;
        if (startTimer) _sampler = new System.Threading.Timer(_ => { try { Sample(); } catch (Exception) { } }, null, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1));
    }

    private static double Now => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    /// <summary>Counts finished matches: the status "matches" is rooms in progress, so a drop means rooms ended.</summary>
    public void Sample()
    {
        var c = _mm.GetStatusCounts(Now);
        lock (_gate)
        {
            if (_lastMatches >= 0 && c.Matches > _lastMatches) _matchesDone += c.Matches - _lastMatches; // new rooms since the last sample
            _lastMatches = c.Matches;
            _samples.Add((DateTime.UtcNow, _matchesDone));
            _samples.RemoveAll(s => DateTime.UtcNow - s.Utc > TimeSpan.FromHours(2));
        }
    }

    private int MatchesLastHour()
    {
        lock (_gate)
        {
            if (_samples.Count == 0) return 0;
            var cutoff = DateTime.UtcNow.AddHours(-1);
            var old = _samples.LastOrDefault(s => s.Utc <= cutoff);
            var first = old == default ? _samples[0] : old;
            return Math.Max(0, _samples[^1].Matches - first.Matches);
        }
    }

    public WebUIInfinite.Shared.Dto.Response.DashboardView Get(bool showIps)
    {
        lock (_gate)
            if (_cached is { } c && DateTime.UtcNow - _cachedAt < TimeSpan.FromSeconds(5)) return c;
        var v = Build(showIps);
        lock (_gate) { _cached = v; _cachedAt = DateTime.UtcNow; }
        return v;
    }

    private WebUIInfinite.Shared.Dto.Response.DashboardView Build(bool showIps)
    {
        var p = _players.Get();
        var counts = _mm.GetStatusCounts(Now);
        var v = new WebUIInfinite.Shared.Dto.Response.DashboardView
        {
            Version = BuildInfo.Version, ServerName = _cfg.ServerName, Region = _cfg.RegionCode,
            UptimeHours = Math.Round((DateTime.UtcNow - _started).TotalHours, 1),
            Online = p.Online, Searching = p.Searching, InMatch = p.InMatch, Rooms = counts.Matches,
            MatchesLastHour = MatchesLastHour(), Draining = MaintenanceGate.Draining,
        };
        try { v.CustomRooms = _customRooms?.Invoke() ?? 0; } catch (Exception) { }
        try { v.ErrorsLastHour = _logs.RecentErrors(60); } catch (Exception) { }
        try
        {
            v.RecentErrors = _logs.RecentErrorLines(5, showIps).Select(l => new WebUIInfinite.Shared.Dto.Response.LogLineDto { File = l.File, Text = l.Text, Error = true }).ToList();
        }
        catch (Exception) { }

        // checks
        v.Checks.Add(PortCheck("Game / web port", TcpPorts(), null));
        var relayPort = _cfg.Relay.Port;
        v.Checks.Add(_cfg.Relay.Enabled ? PortCheck("Relay UDP port " + relayPort, null, UdpPorts(), relayPort) : new() { Name = "Relay", State = "off", Detail = "Relay is off." });
        v.Checks.Add(new() { Name = "Game-packet relaying", State = _cfg.Relay.ForwardData ? "warn" : "ok", Detail = _cfg.Relay.ForwardData ? "On. It should stay off." : "Off (signaling only)." });
        var om = _cfg.OnlineMatching;
        if (om.BuiltinStun)
        {
            var sp0 = om.BuiltinStunPort == 0 ? (int)om.StunPort : (int)om.BuiltinStunPort;
            var udp = UdpPorts();
            v.Checks.Add(udp.Contains(sp0) ? new() { Name = "STUN", State = "ok", Detail = "Built-in STUN is listening on UDP " + sp0 + "." }
                : new() { Name = "STUN", State = "bad", Detail = "Built-in STUN isn't listening on UDP " + sp0 + "." });
        }
        else v.Checks.Add(new() { Name = "STUN", State = "off", Detail = "Using the STUN server at port " + om.StunPort + " (not checked from here)." });
        try
        {
            if (_master?.Invoke() is { } m)
            {
                if (!m.Enabled) v.Checks.Add(new() { Name = "Master server", State = "off", Detail = "Not listed on a master server." });
                else if (m.Phase == "ok") v.Checks.Add(new() { Name = "Master server", State = "ok", Detail = "Last update to the master server worked." });
                else v.Checks.Add(new() { Name = "Master server", State = "bad", Detail = string.IsNullOrWhiteSpace(m.LastError) ? "The master server hasn't answered yet." : "Master server: " + m.LastError });
            }
        }
        catch (Exception) { }
        v.Checks.Add(MaintenanceGate.Draining ? new() { Name = "Maintenance", State = "warn", Detail = "Draining: no new searches." } : new() { Name = "Maintenance", State = "ok", Detail = "Open for matches." });
        try
        {
            var u = _updates.Get();
            v.Checks.Add(u.StagedVersion is { } sv ? new() { Name = "Updates", State = "warn", Detail = "Signed update " + sv + " is ready to install." }
                : new() { Name = "Updates", State = "ok", Detail = u.AutoUpdateEnabled ? "Auto-update is on." : "Auto-update is off." });
        }
        catch (Exception) { }
        try
        {
            if (_fedStatus?.Invoke() is { } fed)
            {
                var peers = fed["peers"] as JsonArray;
                if (fed["enabled"]?.GetValue<bool>() != true) v.Checks.Add(new() { Name = "Federation peers", State = "off", Detail = "Federation is off." });
                else if (peers is null || peers.Count == 0) v.Checks.Add(new() { Name = "Federation peers", State = "warn", Detail = "No peers." });
                else
                {
                    var down = peers.OfType<JsonObject>().Count(o => o["up"]?.GetValue<bool>() == false || o["reachable"]?.GetValue<bool>() == false);
                    v.Checks.Add(down == 0 ? new() { Name = "Federation peers", State = "ok", Detail = peers.Count + " peer(s) connected." }
                        : new() { Name = "Federation peers", State = "bad", Detail = down + " of " + peers.Count + " peer(s) not connected." });
                }
            }
        }
        catch (Exception) { }
        v.Checks.Add(v.ErrorsLastHour >= 20 ? new() { Name = "Errors", State = "bad", Detail = v.ErrorsLastHour + " errors in the last hour." }
            : v.ErrorsLastHour > 0 ? new() { Name = "Errors", State = "warn", Detail = v.ErrorsLastHour + " error(s) in the last hour." }
            : new() { Name = "Errors", State = "ok", Detail = "No errors in the last hour." });
        return v;
    }

    private static HashSet<int> TcpPorts() { try { return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(e => e.Port).ToHashSet(); } catch (Exception) { return new(); } }
    private static HashSet<int> UdpPorts() { try { return IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners().Select(e => e.Port).ToHashSet(); } catch (Exception) { return new(); } }

    private static WebUIInfinite.Shared.Dto.Response.DashboardCheck PortCheck(string name, HashSet<int>? tcp, HashSet<int>? udp, int? port = null)
    {
        if (port is { } p)
            return udp!.Contains(p) ? new() { Name = name, State = "ok", Detail = "Listening." } : new() { Name = name, State = "bad", Detail = "Not listening." };
        var web = tcp!.Where(x => x is 28090 or 80 or 443 or 5000).ToList();
        return tcp.Count > 0 ? new() { Name = name, State = "ok", Detail = "Listening on " + string.Join(", ", tcp.OrderBy(x => x).Take(6)) + "." }
            : new() { Name = name, State = "bad", Detail = "No listening ports found." };
    }

    public void Dispose() => _sampler?.Dispose();
}
