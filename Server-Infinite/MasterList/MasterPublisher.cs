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
        /// <summary>[2026-11-20 F1] Master address this state is for (per-master list only).</summary>
        public string? Url { get; set; }
        /// <summary>[2026-11-20 F1] One entry per master when publishing to several (the fields above = the first).</summary>
        public List<State> Masters { get; set; } = new();
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IMasterHeartbeatSource _src;
    private readonly HttpClient _http;
    private readonly ILogger<MasterPublisher>? _log;
    private readonly Func<DateTime> _utc;
    private readonly string _baseDir;
    private readonly object _gate = new();
    private State _state = new();
    private CancellationTokenSource? _stop;
    private Task? _loop;
    /// <summary>Masters + credentials we registered with (deregister goes there after a switch-off or removal).</summary>
    private readonly Dictionary<string, (string Id, byte[] Key)> _registered = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _asked = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, State> _per = new(StringComparer.OrdinalIgnoreCase);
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
        Url = s.Url, Masters = s.Masters.Select(Clone).ToList(),
    };

    public static string KeyPath(string baseDir, MasterServerConfigurations m) =>
        KeyPath(baseDir, Targets(m).FirstOrDefault()?.KeyFile ?? (string.IsNullOrWhiteSpace(m.KeyFile) ? "master_server.key" : m.KeyFile.Trim()));

    /// <summary>[2026-11-20 F1] One master to publish to and the key file for it (each master issues its own key).</summary>
    public sealed record Target(string Url, string KeyFile);

    public const int MaxMasters = 5;

    /// <summary>[2026-11-20 F1] Masters to publish to: the old single <c>Url</c> (with <c>KeyFile</c>) first, then
    /// <c>Urls</c> with the key file at the same index in <c>KeyFiles</c> (default master_server.N.key, N = 2, 3, ...).
    /// Same master twice = once; at most MaxMasters.</summary>
    public static List<Target> Targets(MasterServerConfigurations m)
    {
        var list = new List<Target>();
        void Add(string? url, string? keyFile)
        {
            if (list.Count >= MaxMasters || !TryMasterUri(url, m.AllowHttp, out var u)) return;
            var norm = u.ToString().TrimEnd('/');
            if (list.Any(t => string.Equals(t.Url, norm, StringComparison.OrdinalIgnoreCase))) return;
            list.Add(new Target(norm, string.IsNullOrWhiteSpace(keyFile) ? "master_server.key" : keyFile.Trim()));
        }
        Add(m.Url, m.KeyFile);
        var urls = m.Urls ?? new();
        for (var i = 0; i < urls.Count; i++)
        {
            var kf = m.KeyFiles is { } k && i < k.Count && !string.IsNullOrWhiteSpace(k[i]) ? k[i] : null;
            // With no old Url, the first Urls entry keeps the old KeyFile so a one-master setup moved into Urls still works.
            kf ??= list.Count == 0 ? m.KeyFile : $"master_server.{list.Count + 1}.key";
            Add(urls[i], kf);
        }
        return list;
    }

    public static string KeyPath(string baseDir, string keyFile) => Path.GetFullPath(Path.Combine(baseDir, keyFile));

    public static string? ReadCredential(string baseDir, string keyFile, out (string Id, byte[] Key)? cred)
    {
        cred = null;
        string text;
        try { var path = KeyPath(baseDir, keyFile); text = File.Exists(path) ? File.ReadAllText(path) : ""; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "The master server key file can't be read."; }
        if (!MasterSigning.TryParseCredential(text, out var id, out var key)) return "Paste the server key you got from the master server's operator.";
        cred = (id, key);
        return null;
    }

    /// <summary>Why publishing can't run with these settings (null = ready). Checks the first master; others are
    /// checked per pass and reported per master.</summary>
    public static string? Problem(MasterServerConfigurations m, string baseDir, out (string Id, byte[] Key)? cred)
    {
        cred = null;
        var targets = Targets(m);
        if (targets.Count == 0) return "Set the master server address (http:// or https://).";
        if (string.IsNullOrWhiteSpace(m.PublicEndpoint)) return "Set this server's public address (what players add, e.g. http://your-host:28080).";
        return ReadCredential(baseDir, targets[0].KeyFile, out cred);
    }

    public static bool TryMasterUri(string? url, out Uri uri) => TryMasterUri(url, allowHttp: true, out uri);

    public static bool TryMasterUri(string? url, bool allowHttp, out Uri uri)
    {
        uri = null!;
        var s = (url ?? "").Trim().TrimEnd('/');
        if (s.Length == 0 || !Uri.TryCreate(s, UriKind.Absolute, out uri!) || uri.UserInfo.Length > 0 || uri.Query.Length > 0)
            return false;
        if (uri.Scheme == Uri.UriSchemeHttps) return true;
        if (uri.Scheme != Uri.UriSchemeHttp) return false;
        if (allowHttp) return true;
        return uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);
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

    public void Dispose() { _stop?.Dispose(); _wake.Dispose(); }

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

    /// <summary>One pass (all masters in parallel). Returns seconds until the next one.</summary>
    public async Task<int> RunOnce(CancellationToken ct)
    {
        var cfg = _src.Config();
        var m = cfg.MasterServer;
        if (!m.Enabled)
        {
            await Deregister(ct);
            lock (_gate) _per.Clear();
            Set(s => { s.Phase = "off"; s.LastError = null; s.Warnings.Clear(); s.Listed = false; s.Masters.Clear(); });
            return 30;
        }
        var problem = Problem(m, _baseDir, out _);
        if (problem is not null)
        {
            await Deregister(ct);
            lock (_gate) _per.Clear();
            Set(s => { s.Phase = "incomplete"; s.LastError = problem; s.Listed = false; s.Masters.Clear(); });
            return 30;
        }
        var targets = Targets(m);
        // Masters that were removed, or whose key changed: leave them first.
        var creds = new Dictionary<string, (string Id, byte[] Key)?>(StringComparer.OrdinalIgnoreCase);
        var credProblems = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in targets)
        {
            var p = ReadCredential(_baseDir, t.KeyFile, out var c);
            creds[t.Url] = c;
            if (p is not null) credProblems[t.Url] = p;
        }
        List<(string Url, string Id, byte[] Key)> leave;
        lock (_gate)
            leave = _registered.Where(r => !creds.TryGetValue(r.Key, out var c) || c is null || c.Value.Id != r.Value.Id)
                .Select(r => (r.Key, r.Value.Id, r.Value.Key)).ToList();
        foreach (var l in leave) await DeregisterOne(l.Url, l.Id, l.Key, ct);
        lock (_gate) foreach (var u in _per.Keys.Where(u => !creds.ContainsKey(u)).ToList()) _per.Remove(u);

        var hb = Build(cfg);
        var waits = await Task.WhenAll(targets.Select(t => OneMaster(t, creds[t.Url], credProblems.GetValueOrDefault(t.Url), hb, m, ct)));
        lock (_gate)
        {
            var states = targets.Select(t => _per.TryGetValue(t.Url, out var st) ? Clone(st) : new State { Url = t.Url }).ToList();
            var first = states[0];
            _state = Clone(first);
            _state.Masters = targets.Count > 1 ? states : new();
        }
        return waits.Min();
    }

    private async Task<int> OneMaster(Target t, (string Id, byte[] Key)? cred, string? credProblem, HeartbeatRequest hb, MasterServerConfigurations m, CancellationToken ct)
    {
        var now = _utc();
        if (cred is null)
        {
            Per(t.Url, s => { s.Phase = "incomplete"; s.LastError = credProblem ?? "No key for this master."; s.Listed = false; });
            return 30;
        }
        var (ok, reply, error) = await Send(t.Url, MasterSigning.HeartbeatPath, cred.Value.Id, cred.Value.Key, hb, m.TimeoutSeconds, ct);
        now = _utc();
        int asked;
        if (ok && reply is not null)
        {
            lock (_gate) { _registered[t.Url] = cred.Value; _asked[t.Url] = reply.HeartbeatSeconds; }
            Per(t.Url, s =>
            {
                var first = s.Phase != "ok";
                s.Phase = "ok"; s.LastOkUtc = now; s.LastAttemptUtc = now; s.LastError = null; s.Listed = reply.Listed; s.ServerId = reply.ServerId;
                s.Warnings = reply.Warnings ?? new(); s.LatestServerVersion = reply.LatestServerVersion; s.LatestGameDataVersion = reply.LatestGameDataVersion; s.Sent++;
                if (first) _log?.LogInformation("master server: published to {Master} as {Id} ({Listed})", Host(t.Url), reply.ServerId, reply.Listed ? "listed" : "unlisted");
            });
        }
        else
        {
            Per(t.Url, s =>
            {
                if (s.LastError != error) _log?.LogWarning("master server: heartbeat to {Master} failed: {Error}", Host(t.Url), error);
                s.Phase = "error"; s.LastAttemptUtc = now; s.LastError = error;
            });
        }
        lock (_gate) asked = _asked.GetValueOrDefault(t.Url);
        var every = asked > 0 ? asked : m.HeartbeatSeconds;
        return ok ? Math.Clamp(every, 10, 300) : Math.Clamp(every * 2, 20, 120);
    }

    public static string NetReason(HttpRequestException ex) => ex.HttpRequestError switch
    {
        HttpRequestError.NameResolutionError => "its name doesn't resolve",
        HttpRequestError.ConnectionError => "connection refused or timed out",
        HttpRequestError.SecureConnectionError => "TLS / certificate problem",
        HttpRequestError.ProxyTunnelError => "proxy error",
        _ => "network error",
    };

    private static string Host(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Authority : url;

    private void Per(string url, Action<State> edit)
    {
        lock (_gate)
        {
            if (!_per.TryGetValue(url, out var st)) _per[url] = st = new State { Url = url };
            edit(st);
        }
    }

    /// <summary>[2026-11-20 F2] The federation node's signed descriptor (null = federation off).</summary>
    public Func<System.Text.Json.Nodes.JsonObject?>? FedDescriptorSource { get; set; }
    /// <summary>[2026-12-08 cross-match links] Federation ids of the peers this server cross-matches with now (null source = federation off:
    /// sent as an empty list, so the list says "own players only" instead of "unknown").</summary>
    public Func<IReadOnlyList<string>>? FedLinksSource { get; set; }
    /// <summary>[2026-11-20 F2] Extra capability tokens ("fed-sign-v1", "fed-queues-v1").</summary>
    public Func<IEnumerable<string>>? FedExtraCaps { get; set; }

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
            RegionCode = RegionCodes.Clean(cfg.RegionCode),
            Caps = new[] { FedCaps.MultiMaster }.Concat(FedExtraCaps?.Invoke() ?? Array.Empty<string>()).Distinct().ToList(),
            Descriptor = FedDescriptorSource?.Invoke(),
            FedLinks = (FedLinksSource?.Invoke() ?? Array.Empty<string>()).ToList(),
            Hub = HubFor(cfg),
        };
    }

    /// <summary>[2026-11-20 card sign-in] The hub's public address when the operator shares it (ShareHub + a usable host);
    /// card sign-in only with HubPass on and the hub's key fingerprint set. Never a token.</summary>
    public static HubInfo? HubFor(CardServerConfig cfg)
    {
        var m = cfg.MasterServer;
        if (!m.ShareHub || string.IsNullOrWhiteSpace(m.HubHost)) return null;
        return new HubInfo { Host = m.HubHost.Trim(), Port = m.HubPort, HubKey = m.HubKey?.Trim(), CardSignin = cfg.HubPass.Enabled }.Cleaned();
    }

    private async Task Deregister(CancellationToken ct)
    {
        List<(string Url, string Id, byte[] Key)> all;
        lock (_gate) all = _registered.Select(r => (r.Key, r.Value.Id, r.Value.Key)).ToList();
        await Task.WhenAll(all.Select(r => DeregisterOne(r.Url, r.Id, r.Key, ct)));
    }

    private async Task DeregisterOne(string url, string id, byte[] key, CancellationToken ct)
    {
        lock (_gate) { _registered.Remove(url); _asked.Remove(url); }
        var (ok, _, error) = await Send(url, MasterSigning.DeregisterPath, id, key, new { }, 5, ct);
        if (ok) _log?.LogInformation("master server: left the list on {Master}", Host(url));
        else _log?.LogDebug("master server: deregister on {Master} failed: {Error}", Host(url), error);
    }

    private async Task<(bool Ok, HeartbeatReply? Reply, string? Error)> Send(string masterUrl, string path, string id, byte[] key, object body, int timeoutSeconds, CancellationToken ct)
    {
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
        // [2026-11-20] no ex.Message: it carries the master's host:port, which Settings masks unless "Show addresses" is on
        catch (HttpRequestException ex) { return (false, null, "Can't reach the master server: " + NetReason(ex) + "."); }
    }

    private void Set(Action<State> edit) { lock (_gate) edit(_state); }
}
