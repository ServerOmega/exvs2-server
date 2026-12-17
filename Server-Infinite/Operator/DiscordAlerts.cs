using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ServerInfinite.Operator;

/// <summary>
/// [2026-12-17 alerts] Optional Discord webhook alerts: server started/stopping, signed update ready, error spike,
/// federation peer dropped. Checks run on a 1-minute timer, never on the match path. Messages carry no player names or IPs.
/// </summary>
public sealed class DiscordAlerts : IDisposable
{
    private readonly OperatorSecuritySettings _sec;
    private readonly HttpClient _http;
    private readonly LogManager? _logs;
    private readonly UpdateStatusService? _updates;
    private readonly Func<JsonObject?>? _fed;
    private readonly string _serverName;
    private readonly System.Threading.Timer? _timer;
    private readonly HashSet<string> _downPeers = new();
    private string? _lastStaged;
    private DateTime _lastSpike = DateTime.MinValue;
    private int _busy;

    public DiscordAlerts(OperatorSecuritySettings sec, string serverName, LogManager? logs = null, UpdateStatusService? updates = null,
        Func<JsonObject?>? fed = null, HttpClient? http = null, bool startTimer = true)
    {
        _sec = sec; _serverName = serverName; _logs = logs; _updates = updates; _fed = fed;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        if (startTimer) _timer = new System.Threading.Timer(_ => _ = CheckAsync(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    public bool Configured => _sec.Get().DiscordWebhook.Length > 0;

    public async Task<bool> SendAsync(string text)
    {
        var url = _sec.Get().DiscordWebhook;
        if (url.Length == 0) return false;
        try
        {
            var body = JsonSerializer.Serialize(new { content = text.Length > 1900 ? text[..1900] : text, allowed_mentions = new { parse = Array.Empty<string>() } });
            using var res = await _http.PostAsync(url, new StringContent(body, Encoding.UTF8, "application/json"));
            return res.IsSuccessStatusCode;
        }
        catch (Exception) { return false; }
    }

    private string Name => _serverName.Length > 0 ? _serverName : "EXVS2 server";

    public async Task CheckAsync()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            var s = _sec.Get();
            if (s.DiscordWebhook.Length == 0) return;
            if (s.AlertUpdateAvailable && _updates is not null)
            {
                var staged = _updates.Get().StagedVersion;
                if (staged is not null && staged != _lastStaged) { _lastStaged = staged; await SendAsync($"{Name}: signed update {staged} is ready to install."); }
            }
            if (s.AlertErrorSpike && _logs is not null)
            {
                var n = _logs.RecentErrors(10);
                if (n >= s.ErrorSpikeThreshold && DateTime.UtcNow - _lastSpike > TimeSpan.FromMinutes(30))
                {
                    _lastSpike = DateTime.UtcNow;
                    await SendAsync($"{Name}: {n} errors in the last 10 minutes.");
                }
            }
            if (s.AlertPeerDropped && _fed?.Invoke() is { } fed && fed["peers"] is JsonArray peers)
            {
                var nowDown = new HashSet<string>();
                foreach (var p in peers.OfType<JsonObject>())
                {
                    var up = p["up"]?.GetValue<bool>() ?? p["reachable"]?.GetValue<bool>() ?? false;
                    var name = p["name"]?.ToString() ?? p["serverId"]?.ToString() ?? "?";
                    if (!up) nowDown.Add(name);
                }
                foreach (var p in nowDown.Where(p => !_downPeers.Contains(p))) await SendAsync($"{Name}: federation peer {p} dropped.");
                foreach (var p in _downPeers.Where(p => !nowDown.Contains(p)).ToList()) await SendAsync($"{Name}: federation peer {p} is back.");
                _downPeers.Clear();
                foreach (var p in nowDown) _downPeers.Add(p);
            }
        }
        catch (Exception) { }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    /// <summary>
    /// Called at startup. A process can't report its own outage, so it leaves a marker file while running and removes it
    /// on a clean stop. If the marker is still there at the next start, the last stop wasn't clean (crash, power loss,
    /// kill) and an alert says so. Also sends "started" when AlertRestart is on.
    /// </summary>
    public async Task OnStartedAsync(string markerPath)
    {
        var unclean = false;
        try { unclean = File.Exists(markerPath); File.WriteAllText(markerPath, DateTime.UtcNow.ToString("o")); } catch (Exception) { }
        var s = _sec.Get();
        if (s.DiscordWebhook.Length == 0 || !s.AlertRestart) return;
        await SendAsync(unclean ? Name + ": started again after an unexpected stop." : Name + ": started.");
    }

    public async Task OnStoppingAsync(string markerPath)
    {
        try { if (File.Exists(markerPath)) File.Delete(markerPath); } catch (Exception) { }
        var s = _sec.Get();
        if (s.DiscordWebhook.Length == 0 || !s.AlertRestart) return;
        await SendAsync(Name + ": stopping (restart or shutdown).");
    }

    public void Dispose() { _timer?.Dispose(); _http.Dispose(); }
}
