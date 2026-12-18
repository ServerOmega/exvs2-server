using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Exvs2.Master.Protocol;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;

namespace ServerInfinite.MasterList;

/// <summary>
/// Optional master-server shared-config sync (on by default via MasterServer.SyncConfig = true).
/// Periodically fetches GET /api/v1/shared-config from the configured master server, validates every key
/// against <see cref="SharedConfigCatalog"/>, and applies effective values in-memory to <see cref="CardServerConfig"/>
/// and <see cref="Matchmaker"/> without clobbering the operator's saved local values in server.json.
/// Turning SyncConfig off immediately reverts to local server.json settings.
/// </summary>
public sealed class MasterConfigSyncService : IHostedService, IDisposable
{
    public const string CacheFileName = "master_shared_config_cache.json";
    public const int MaxResponseBytes = 256 * 1024;

    public sealed class State
    {
        public bool Enabled { get; set; } = true;
        public string Phase { get; set; } = "no_master"; // off | no_master | ok | fallback | error
        public string? MasterUrl { get; set; }
        public DateTime? LastSyncUtc { get; set; }
        public DateTime? LastAttemptUtc { get; set; }
        public string? LastError { get; set; }
        public long Version { get; set; }
        public string? Hash { get; set; }
        public DateTime? UpdatedAtUtc { get; set; }
        public Dictionary<string, string> AppliedKeys { get; set; } = new(StringComparer.Ordinal);
        public List<string> IgnoredKeys { get; set; } = new();
    }

    private sealed class CachedFile
    {
        public string MasterUrl { get; set; } = "";
        public DateTime SavedAtUtc { get; set; }
        public SharedConfigSnapshot Snapshot { get; set; } = new();
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Func<CardServerConfig> _readLocal;
    private readonly CardServerConfig _live;
    private readonly Matchmaker? _matchmaker;
    private readonly HttpClient _http;
    private readonly string _cachePath;
    private readonly ILogger<MasterConfigSyncService>? _log;
    private readonly Func<DateTime> _utc;
    private readonly CardServerConfig _initialLocalBaseline;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _wake = new(0, 1);

    private State _state = new();
    private string? _cachedMasterUrl;
    private SharedConfigSnapshot? _lastGood;
    private CancellationTokenSource? _stop;
    private Task? _loop;

    public MasterConfigSyncService(
        Func<CardServerConfig> readLocalConfig,
        CardServerConfig liveConfig,
        Matchmaker? matchmaker,
        HttpClient http,
        string baseDir,
        ILogger<MasterConfigSyncService>? log = null,
        Func<DateTime>? utcNow = null)
    {
        _readLocal = readLocalConfig;
        _live = liveConfig;
        _matchmaker = matchmaker;
        _http = http;
        _cachePath = Path.Combine(Path.GetFullPath(baseDir), CacheFileName);
        _log = log;
        _utc = utcNow ?? (() => DateTime.UtcNow);
        _initialLocalBaseline = SharedConfigApplier.CloneAllowedBaseline(liveConfig);
    }

    public State Current
    {
        get
        {
            lock (_gate) return Clone(_state);
        }
    }

    private static State Clone(State s) => new()
    {
        Enabled = s.Enabled,
        Phase = s.Phase,
        MasterUrl = s.MasterUrl,
        LastSyncUtc = s.LastSyncUtc,
        LastAttemptUtc = s.LastAttemptUtc,
        LastError = s.LastError,
        Version = s.Version,
        Hash = s.Hash,
        UpdatedAtUtc = s.UpdatedAtUtc,
        AppliedKeys = new Dictionary<string, string>(s.AppliedKeys, StringComparer.Ordinal),
        IgnoredKeys = s.IgnoredKeys.ToList(),
    };

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var local = SafeReadLocal();
            var targets = MasterPublisher.Targets(local.MasterServer);
            if (!local.MasterServer.SyncConfig)
            {
                ApplyLocalOnly(local, targets.FirstOrDefault()?.Url, enabled: false);
            }
            else if (targets.Count == 0)
            {
                ApplyLocalOnly(local, null, enabled: true);
            }
            else
            {
                var url = targets[0].Url;
                TryLoadCache(url);
                if (_lastGood is not null)
                    ApplyEffective(local, url, _lastGood, phase: "fallback", error: null, syncUtc: null, attemptUtc: null);
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Master config sync: startup initialization failed; using local config");
        }

        _stop = new CancellationTokenSource();
        _loop = Task.Run(() => Loop(_stop.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_stop is null) return;
        _stop.Cancel();
        Wake();
        if (_loop is not null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken); }
            catch (OperationCanceledException) { }
            catch (TimeoutException) { }
        }
    }

    public void Dispose()
    {
        _stop?.Dispose();
        _wake.Dispose();
    }

    public void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Immediately restores local server.json settings when an operator turns config sync off.</summary>
    public void ApplyOptOutImmediately()
    {
        var local = SafeReadLocal();
        var url = MasterPublisher.Targets(local.MasterServer).FirstOrDefault()?.Url;
        ApplyLocalOnly(local, url, enabled: false);
        Wake();
    }

    private async Task Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            int interval = 60;
            try
            {
                interval = await SyncOnceAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log?.LogWarning(ex, "Master config sync: unexpected error; keeping current config");
            }

            try { await _wake.WaitAsync(TimeSpan.FromSeconds(Math.Clamp(interval, 10, 3600)), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    public async Task<int> SyncOnceAsync(CancellationToken ct = default)
    {
        var local = SafeReadLocal();
        var m = local.MasterServer;
        var interval = Math.Clamp(m.ConfigSyncSeconds, 10, 3600);
        var targets = MasterPublisher.Targets(m);
        var primaryUrl = targets.FirstOrDefault()?.Url;

        if (!m.SyncConfig)
        {
            ApplyLocalOnly(local, primaryUrl, enabled: false);
            return interval;
        }

        if (primaryUrl is null)
        {
            ApplyLocalOnly(local, null, enabled: true);
            return interval;
        }

        var now = _utc();
        if (!string.Equals(_cachedMasterUrl, primaryUrl, StringComparison.OrdinalIgnoreCase))
        {
            _lastGood = null;
            _cachedMasterUrl = primaryUrl;
            TryLoadCache(primaryUrl);
        }

        var timeout = TimeSpan.FromSeconds(Math.Clamp(m.TimeoutSeconds, 3, 30));
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(timeout);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, primaryUrl + SharedConfigCatalog.Path);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (_lastGood is { Hash.Length: > 0 } cached)
                req.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("\"" + cached.Hash + "\""));

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);

            if (resp.StatusCode == HttpStatusCode.NotModified && _lastGood is not null)
            {
                ApplyEffective(local, primaryUrl, _lastGood, phase: "ok", error: null, syncUtc: now, attemptUtc: now);
                return interval;
            }

            if (!resp.IsSuccessStatusCode)
            {
                HandleFailure(local, primaryUrl, now, $"Master returned HTTP {(int)resp.StatusCode}.");
                return interval;
            }

            var body = await ReadBoundedAsync(resp.Content, MaxResponseBytes, reqCts.Token);
            if (body is null)
            {
                HandleFailure(local, primaryUrl, now, "Master shared-config response exceeded size limit.");
                return interval;
            }

            SharedConfigSnapshot? snap;
            try
            {
                snap = JsonSerializer.Deserialize<SharedConfigSnapshot>(body, Json);
            }
            catch (JsonException)
            {
                HandleFailure(local, primaryUrl, now, "Master returned malformed shared-config JSON.");
                return interval;
            }

            if (snap is null || snap.Values is null)
            {
                HandleFailure(local, primaryUrl, now, "Master returned an empty shared-config payload.");
                return interval;
            }

            // Re-verify canonical hash locally from the filtered allowlist so status is always accurate
            var clean = SharedConfigCatalog.FilterAndValidate(snap.Values, out var rejected);
            var canonicalHash = string.IsNullOrWhiteSpace(snap.Hash) ? SharedConfigCatalog.ComputeHash(clean) : snap.Hash.Trim().ToLowerInvariant();
            snap.Hash = canonicalHash;

            _lastGood = snap;
            _cachedMasterUrl = primaryUrl;
            SaveCacheBestEffort(primaryUrl, snap, now);
            ApplyEffective(local, primaryUrl, snap, phase: "ok", error: null, syncUtc: now, attemptUtc: now);

            if (rejected.Count > 0)
                _log?.LogWarning("Master config sync: ignored {Count} disallowed/invalid key(s): {Keys}", rejected.Count, string.Join(", ", rejected.Take(10)));

            return interval;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException)
        {
            HandleFailure(local, primaryUrl, now, "Could not reach master server: " + ex.Message);
            return interval;
        }
    }

    private void HandleFailure(CardServerConfig local, string primaryUrl, DateTime now, string reason)
    {
        _log?.LogWarning("Master config sync ({Url}): {Reason}", primaryUrl, reason);
        if (_lastGood is not null && string.Equals(_cachedMasterUrl, primaryUrl, StringComparison.OrdinalIgnoreCase))
        {
            ApplyEffective(local, primaryUrl, _lastGood, phase: "fallback", error: reason, syncUtc: null, attemptUtc: now);
        }
        else
        {
            lock (_gate)
            {
                SharedConfigApplier.CopyAllowedValues(local, _live);
                if (_matchmaker is not null) SharedConfigApplier.ApplyToMatchmaker(_matchmaker, _live);
                _state = new State
                {
                    Enabled = true,
                    Phase = "error",
                    MasterUrl = primaryUrl,
                    LastSyncUtc = _state.LastSyncUtc,
                    LastAttemptUtc = now,
                    LastError = reason,
                    Version = 0,
                    Hash = null,
                    UpdatedAtUtc = null,
                    AppliedKeys = new(StringComparer.Ordinal),
                    IgnoredKeys = new(),
                };
            }
        }
    }

    private void ApplyLocalOnly(CardServerConfig local, string? masterUrl, bool enabled)
    {
        lock (_gate)
        {
            SharedConfigApplier.CopyAllowedValues(local, _live);
            if (_matchmaker is not null) SharedConfigApplier.ApplyToMatchmaker(_matchmaker, _live);
            _state = new State
            {
                Enabled = enabled,
                Phase = enabled ? "no_master" : "off",
                MasterUrl = masterUrl,
                LastSyncUtc = _state.LastSyncUtc,
                LastAttemptUtc = _state.LastAttemptUtc,
                LastError = null,
                Version = 0,
                Hash = null,
                UpdatedAtUtc = null,
                AppliedKeys = new(StringComparer.Ordinal),
                IgnoredKeys = new(),
            };
        }
    }

    private void ApplyEffective(
        CardServerConfig local,
        string masterUrl,
        SharedConfigSnapshot snap,
        string phase,
        string? error,
        DateTime? syncUtc,
        DateTime? attemptUtc)
    {
        lock (_gate)
        {
            // Always start from the operator's saved local baseline so removing a key on master reverts cleanly
            SharedConfigApplier.CopyAllowedValues(local, _live);
            SharedConfigApplier.ApplySnapshotValues(_live, snap.Values, out var applied, out var ignored);
            if (_matchmaker is not null) SharedConfigApplier.ApplyToMatchmaker(_matchmaker, _live);

            _state = new State
            {
                Enabled = true,
                Phase = phase,
                MasterUrl = masterUrl,
                LastSyncUtc = syncUtc ?? _state.LastSyncUtc,
                LastAttemptUtc = attemptUtc ?? _state.LastAttemptUtc,
                LastError = error,
                Version = snap.Version,
                Hash = snap.Hash,
                UpdatedAtUtc = snap.UpdatedAtUtc,
                AppliedKeys = applied,
                IgnoredKeys = ignored,
            };
        }
    }

    private CardServerConfig SafeReadLocal()
    {
        try
        {
            var cfg = _readLocal();
            if (cfg is not null) return cfg;
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Master config sync: failed reading local server.json; falling back to startup baseline");
        }
        return _initialLocalBaseline;
    }

    private void TryLoadCache(string masterUrl)
    {
        try
        {
            if (!File.Exists(_cachePath)) return;
            var text = File.ReadAllText(_cachePath);
            var cached = JsonSerializer.Deserialize<CachedFile>(text, Json);
            if (cached?.Snapshot?.Values is null) return;
            if (!string.Equals(cached.MasterUrl, masterUrl, StringComparison.OrdinalIgnoreCase)) return;
            _lastGood = cached.Snapshot;
            _cachedMasterUrl = masterUrl;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Ignore corrupt/unreadable cache file
        }
    }

    private void SaveCacheBestEffort(string masterUrl, SharedConfigSnapshot snap, DateTime now)
    {
        try
        {
            var payload = new CachedFile { MasterUrl = masterUrl, SavedAtUtc = now, Snapshot = snap };
            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
            var tmp = _cachePath + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, _cachePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cache persistence is best-effort only
        }
    }

    private static async Task<string?> ReadBoundedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is > 0 and var cl && cl > maxBytes) return null;
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        int total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buf, ct);
            if (read == 0) break;
            total += read;
            if (total > maxBytes) return null;
            ms.Write(buf, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
