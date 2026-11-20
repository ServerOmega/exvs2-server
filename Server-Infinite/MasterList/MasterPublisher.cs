using System.Net.Http.Headers;
using System.Text.Json;
using Exvs2.Master.Protocol;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;

namespace ServerInfinite.MasterList;

/// <summary>What the publisher needs from the rest of the server (swappable in tests).</summary>
public interface IMasterHeartbeatSource
{
    /// <summary>The saved settings (server.json), so turning publishing on or off needs no restart.</summary>
    CardServerConfig Config();
    MatchmakerStatusReply Status();
    /// <summary>Public, switched-on LMs of the relay hub (empty when none is configured).</summary>
    IReadOnlyList<LmSummary> PublicLms();
    /// <summary>[2026-11-20] The running connection-filter policy (live config: it takes effect at start). Null = not sent.</summary>
    ConnFilterInfo? ConnFilter() => null;
}

/// <summary>
/// [exvs2-lobbies 2026-11-19] Opt-in master server publishing (docs/MASTER-SERVER.md). While MasterServer.Enabled is on
/// and the settings are complete, sends a signed heartbeat every HeartbeatSeconds (or what the master asks for). When it
/// is switched off, or the server stops, it tells the master once (deregister). Off = no network traffic at all.
/// Failures are logged and shown on the Settings page; they never affect matchmaking.
/// </summary>
public sealed class MasterPublisher : IHostedService, IDisposable
{
    public sealed class State
    {
        public string Phase { get; set; } = "off";   // off | incomplete | ok | error
        public DateTime? LastOkUtc { get; set; }
        public DateTime? LastAttemptUtc { get; set; }
        public string? LastError { get; set; }
        public bool Listed { get; set; }
        public string? ServerId { get; set; }
        public List<string> Warnings { get; set; } = new();
        public string? LatestServerVersion { get; set; }
        public string? LatestGameDataVersion { get; set; }
        public int Sent { get; set; }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IMasterHeartbeatSource _src;
    private readonly HttpClient _http;
    private readonly ILogger<MasterPublisher>? _log;
    private readonly Func<DateTime> _utc;
    private readonly string _baseDir;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly object _gate = new();
    private State _state = new();
    private CancellationTokenSource? _stop;
    private Task? _loop;
    /// <summary>Master + credential we last registered with (deregister goes there after a switch-off).</summary>
    private (string Url, string Id, byte[] Key)? _registered;
    private int _askedSeconds;
    private readonly SemaphoreSlim _wake = new(0, 1);

    public MasterPublisher(IMasterHeartbeatSource src, HttpClient http, string baseDir, ILogger<MasterPublisher>? log = null, Func<DateTime>? utcNow = null)
    {
        _src = src;
        _http = http;
        _baseDir = baseDir;
        _log = log;
        _utc = utcNow ?? (() => DateTime.UtcNow);
    }

    public State Current { get { lock (_gate) return Clone(_state); } }

    private static State Clone(State s) => new()
    {
        Phase = s.Phase, LastOkUtc = s.LastOkUtc, LastAttemptUtc = s.LastAttemptUtc, LastError = s.LastError, Listed = s.Listed, ServerId = s.ServerId,
        Warnings = s.Warnings.ToList(), LatestServerVersion = s.LatestServerVersion, LatestGameDataVersion = s.LatestGameDataVersion, Sent = s.Sent,
    };

    public static string KeyPath(string baseDir, MasterServerConfigurations m) =>
        Path.GetFullPath(Path.Combine(baseDir, string.IsNullOrWhiteSpace(m.KeyFile) ? "master_server.key" : m.KeyFile.Trim()));

    /// <summary>Why publishing can't run with these settings (null = ready).</summary>
    public static string? Problem(MasterServerConfigurations m, string baseDir, out (string Id, byte[] Key)? cred)
    {
        cred = null;
        if (!TryMasterUri(m.Url, out _)) return "Set the master server address (http:// or https://).";
        if (string.IsNullOrWhiteSpace(m.PublicEndpoint)) return "Set this server's public address (what players add, e.g. http://your-host:28080).";
        var path = KeyPath(baseDir, m);
        string text;
        try { text = File.Exists(path) ? File.ReadAllText(path) : ""; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "The master server key file can't be read."; }
        if (!MasterSigning.TryParseCredential(text, out var id, out var key)) return "Paste the server key you got from the master server's operator.";
        cred = (id, key);
        return null;
    }

    public static bool TryMasterUri(string? url, out Uri uri)
    {
        uri = null!;
        var s = (url ?? "").Trim().TrimEnd('/');
        return s.Length > 0 && Uri.TryCreate(s, UriKind.Absolute, out uri!) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && uri.UserInfo.Length == 0 && uri.Query.Length == 0;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _stop = new CancellationTokenSource();
        _loop = Task.Run(() => Loop(_stop.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stop?.Cancel();
        if (_loop is not null) { try { await _loop; } catch (OperationCanceledException) { } }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(3));
        await Deregister(cts.Token);
    }

    public void Dispose() { _stop?.Dispose(); _sendGate.Dispose(); _wake.Dispose(); }

    /// <summary>Settings changed or "Publish now": run a pass right away.</summary>
    public void Wake() { try { if (_wake.CurrentCount == 0) _wake.Release(); } catch (SemaphoreFullException) { } }

    private async Task Loop(CancellationToken stop)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(2), stop); } catch (OperationCanceledException) { return; }
        while (!stop.IsCancellationRequested)
        {
            int wait;
            try { wait = await RunOnce(stop); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log?.LogWarning("master server: {Error}", ex.Message); wait = 60; }
            catch (OperationCanceledException) { break; }
            try { await _wake.WaitAsync(TimeSpan.FromSeconds(wait), stop); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>One pass. Returns seconds until the next one.</summary>
    public async Task<int> RunOnce(CancellationToken ct)
    {
        var cfg = _src.Config();
        var m = cfg.MasterServer;
        if (!m.Enabled)
        {
            await Deregister(ct);
            Set(s => { s.Phase = "off"; s.LastError = null; s.Warnings.Clear(); s.Listed = false; });
            return 30;
        }
        var problem = Problem(m, _baseDir, out var cred);
        if (problem is not null)
        {
            await Deregister(ct);
            Set(s => { s.Phase = "incomplete"; s.LastError = problem; s.Listed = false; });
            return 30;
        }
        TryMasterUri(m.Url, out var master);
        var masterUrl = master.ToString().TrimEnd('/');
        // Switched to another master or key: leave the old one first.
        if (_registered is { } r && (r.Url != masterUrl || r.Id != cred!.Value.Id)) await Deregister(ct);

        var hb = Build(cfg);
        var (ok, reply, error) = await Send(masterUrl, MasterSigning.HeartbeatPath, cred!.Value.Id, cred.Value.Key, hb, m.TimeoutSeconds, ct);
        var now = _utc();
        if (ok && reply is not null)
        {
            _registered = (masterUrl, cred.Value.Id, cred.Value.Key);
            _askedSeconds = reply.HeartbeatSeconds;
            Set(s =>
            {
                var first = s.Phase != "ok";
                s.Phase = "ok"; s.LastOkUtc = now; s.LastAttemptUtc = now; s.LastError = null; s.Listed = reply.Listed; s.ServerId = reply.ServerId;
                s.Warnings = reply.Warnings ?? new(); s.LatestServerVersion = reply.LatestServerVersion; s.LatestGameDataVersion = reply.LatestGameDataVersion; s.Sent++;
                if (first) _log?.LogInformation("master server: published as {Id} ({Listed})", reply.ServerId, reply.Listed ? "listed" : "unlisted");
            });
        }
        else
        {
            Set(s =>
            {
                if (s.LastError != error) _log?.LogWarning("master server: heartbeat failed: {Error}", error);
                s.Phase = "error"; s.LastAttemptUtc = now; s.LastError = error;
            });
        }
        var every = _askedSeconds > 0 ? _askedSeconds : m.HeartbeatSeconds;
        return ok ? Math.Clamp(every, 10, 300) : Math.Clamp(every * 2, 20, 120);
    }

    public HeartbeatRequest Build(CardServerConfig cfg)
    {
        var m = cfg.MasterServer;
        var st = _src.Status();
        return new HeartbeatRequest
        {
            Name = (string.IsNullOrWhiteSpace(m.PublicName) ? cfg.ServerName : m.PublicName).Trim(),
            Region = m.Region.Trim(),
            Description = m.Description.Trim(),
            Endpoint = m.PublicEndpoint.Trim(),
            Version = BuildInfo.CleanVersion(st.Version) ?? BuildInfo.Version,
            GameVersion = BuildInfo.CleanVersion(cfg.PlayerList.GameVersion) ?? BuildInfo.DefaultGameVersion,
            Online = st.Online, Searching = st.Searching, InMatch = st.InMatch, Matches = st.Matches,
            Lms = m.ShareLms ? _src.PublicLms().Take(32).ToList() : new(),
            Listed = m.Listed,
            SharedQueues = m.SharedQueues,
            Boot = st.Boot,
            ConnFilter = _src.ConnFilter(),
        };
    }

    private async Task Deregister(CancellationToken ct)
    {
        if (_registered is not { } r) return;
        _registered = null;
        var (ok, _, error) = await Send(r.Url, MasterSigning.DeregisterPath, r.Id, r.Key, new { }, 5, ct);
        if (ok) _log?.LogInformation("master server: left the master list");
        else _log?.LogDebug("master server: deregister failed: {Error}", error);
    }

    private async Task<(bool Ok, HeartbeatReply? Reply, string? Error)> Send(string masterUrl, string path, string id, byte[] key, object body, int timeoutSeconds, CancellationToken ct)
    {
        await _sendGate.WaitAsync(ct);
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(body, Json);
            var ts = new DateTimeOffset(_utc()).ToUnixTimeSeconds();
            var nonce = MasterSigning.NewNonce();
            using var req = new HttpRequestMessage(HttpMethod.Post, masterUrl + path) { Content = new ByteArrayContent(bytes) };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            req.Headers.Add(MasterSigning.HeaderServer, id);
            req.Headers.Add(MasterSigning.HeaderTimestamp, ts.ToString(System.Globalization.CultureInfo.InvariantCulture));
            req.Headers.Add(MasterSigning.HeaderNonce, nonce);
            req.Headers.Add(MasterSigning.HeaderSignature, MasterSigning.Sign(key, "POST", new Uri(masterUrl + path).AbsolutePath, ts, nonce, bytes));
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 2, 60)));
            using var res = await _http.SendAsync(req, cts.Token);
            HeartbeatReply? reply = null;
            try { reply = await res.Content.ReadFromJsonAsync<HeartbeatReply>(Json, cts.Token); }
            catch (Exception ex) when (ex is JsonException or NotSupportedException) { }
            if (res.IsSuccessStatusCode && reply is { Ok: true }) return (true, reply, null);
            var msg = reply?.Error ?? res.ReasonPhrase ?? "error";
            return (false, reply, (int)res.StatusCode switch
            {
                401 when msg.StartsWith("clock", StringComparison.Ordinal) => "The master refused the heartbeat: this PC's clock is off. Sync the clock.",
                401 => "The master refused the server key. Check that the key is current.",
                403 => "The master operator has disabled this server's key.",
                409 => "Another server already uses this public address on the master.",
                429 => "The master is rate limiting this server; it will retry.",
                400 => "The master refused the heartbeat: " + msg,
                _ => $"Master server error ({(int)res.StatusCode}): {msg}",
            });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (false, null, "The master server didn't answer in time."); }
        catch (HttpRequestException ex) { return (false, null, "Can't reach the master server: " + ex.Message); }
        finally { _sendGate.Release(); }
    }

    private void Set(Action<State> edit) { lock (_gate) edit(_state); }
}
