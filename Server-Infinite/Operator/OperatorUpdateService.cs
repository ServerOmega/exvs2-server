using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ServerInfinite.AutoUpdate;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Operator;

/// <summary>
/// The Update page. It reads the updater's own state and log, and starts the same signed update the timer runs.
/// It does not install a build the updater would refuse.
/// </summary>
public sealed class OperatorUpdateService
{
    private readonly IOptions<CardServerConfig> _cfg;
    private readonly ServerJsonStore _store;
    private readonly ILogger _log;
    private readonly string _install;
    private readonly string _stateDir;
    private readonly Func<(int Online, int Searching, int InMatch, int Matches)> _activity;
    private readonly Func<CancellationToken, Task<string?>>? _fetch;
    private readonly Func<CancellationToken, Task<int>>? _run;
    private readonly Func<IReadOnlyList<string>> _keys;
    private readonly object _gate = new();
    private int _running;
    private string _progress = "";
    private DateTime? _manualCheckUtc;
    private string? _latestVersion;
    private bool _latestKnown;
    private string? _feedNote;
    private FileStream? _lock;

    public OperatorUpdateService(IOptions<CardServerConfig> cfg, ServerJsonStore store, ILogger log, string installDir,
        Func<(int Online, int Searching, int InMatch, int Matches)>? activity = null,
        Func<CancellationToken, Task<string?>>? fetchFeed = null,
        Func<CancellationToken, Task<int>>? runUpdate = null,
        Func<IReadOnlyList<string>>? keys = null)
    {
        _cfg = cfg;
        _store = store;
        _log = log;
        _install = Path.GetFullPath(installDir);
        _stateDir = AutoUpdater.DefaultStateDir(_install);
        _activity = activity ?? (() => (0, 0, 0, 0));
        _fetch = fetchFeed;
        _run = runUpdate;
        _keys = keys ?? (() => ReleaseSignature.TrustedKeys);
    }

    public OperatorUpdateStatusResponse View()
    {
        var au = _cfg.Value.AutoUpdate ?? new AutoUpdateConfigurations();
        var state = ReadState();
        var lines = OperatorUpdateLog.Tail(Path.Combine(_stateDir, "update.log"));
        var last = Later(state.LastCheckUtc, _manualCheckUtc);
        var interval = TimeSpan.FromMinutes(Math.Max(15, au.CheckIntervalMinutes));
        var act = SafeActivity();
        var busy = act.Online > 0 || act.Searching > 0 || act.InMatch > 0 || act.Matches > 0;
        string progress;
        lock (_gate) progress = _progress;
        return new OperatorUpdateStatusResponse
        {
            Version = BuildInfo.Version,
            Build = string.IsNullOrEmpty(BuildInfo.Commit) ? "unknown" : BuildInfo.Commit,
            LatestVersion = _latestVersion,
            LatestKnown = _latestKnown,
            UpToDate = _latestKnown && IsUpToDate(_latestVersion),
            FeedNote = _feedNote,
            Enabled = au.Enabled,
            Channel = string.IsNullOrWhiteSpace(au.Channel) ? "stable" : au.Channel.Trim(),
            LastCheckUtc = Format(last),
            NextCheckUtc = au.Enabled && last is { } t ? Format(t + interval) : null,
            LastResult = LastResult(state, lines),
            UpdateRunning = Volatile.Read(ref _running) == 1,
            Progress = progress,
            Busy = busy,
            Online = act.Online,
            Searching = act.Searching,
            InMatch = act.InMatch,
            CanInstall = _keys().Count > 0,
            Lines = lines,
        };
    }

    public async Task<OperatorUpdateStatusResponse> CheckNow(CancellationToken ct)
    {
        _log.LogInformation("Operator update: check now");
        await RefreshFeed(ct);
        _manualCheckUtc = DateTime.UtcNow;
        return View();
    }

    public OperatorUpdateActionResponse UpdateNow(bool confirmBusy)
    {
        _log.LogInformation("Operator update: update now");
        if (_keys().Count == 0)
        {
            _log.LogInformation("Operator update: refused, no signing key");
            return new OperatorUpdateActionResponse { Status = "unsigned", Message = ReleaseSignature.NoKeyMessage, View = View() };
        }
        if (Volatile.Read(ref _running) == 1)
        {
            _log.LogInformation("Operator update: refused, already running");
            return new OperatorUpdateActionResponse { Status = "running", Message = "An update is already running.", View = View() };
        }
        var view = View();
        if (view.Busy && !confirmBusy)
        {
            _log.LogInformation("Operator update: waiting for a confirm because players or matches are active");
            return new OperatorUpdateActionResponse
            {
                NeedsConfirm = true, Status = "busy",
                Message = "Players or matches are active. Updating restarts the server.",
                View = view,
            };
        }
        if (!TryLock())
        {
            _log.LogInformation("Operator update: refused, already running");
            return new OperatorUpdateActionResponse { Status = "running", Message = "An update is already running.", View = View() };
        }
        if (view.Busy) _log.LogInformation("Operator update: confirmed while players or matches are active");
        Volatile.Write(ref _running, 1);
        lock (_gate) _progress = "Starting the signed update.";
        _ = Task.Run(async () =>
        {
            try
            {
                var code = _run is not null
                    ? await _run(CancellationToken.None)
                    : await RunExistingUpdater(CancellationToken.None);
                lock (_gate) _progress = code == AutoUpdater.ExitOk ? "The update finished."
                    : code == AutoUpdater.ExitReverted ? "The update was undone. This server is still on the previous build."
                    : "The update did not install.";
                _log.LogInformation("Operator update: finished with code {Code}", code);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                lock (_gate) _progress = "The update did not install.";
                _log.LogInformation("Operator update: failed ({Kind})", e.GetType().Name);
            }
            finally
            {
                Volatile.Write(ref _running, 0);
                ReleaseLock();
            }
        });
        return new OperatorUpdateActionResponse { Started = true, Status = "started", Message = "The signed update has started.", View = View() };
    }

    public OperatorUpdateActionResponse SetEnabled(bool enabled)
    {
        var write = _store.Update(section =>
        {
            var au = ServerJsonStore.Obj(section, "AutoUpdate");
            au["Enabled"] = enabled;
        });
        if (!write.Ok)
            return new OperatorUpdateActionResponse { Status = "bad", Message = write.Error ?? "Could not save that.", View = View() };
        _cfg.Value.AutoUpdate.Enabled = enabled;
        _log.LogInformation("Operator update: auto-update {State}", enabled ? "on" : "off");
        return new OperatorUpdateActionResponse { Started = true, Status = "ok", Message = enabled ? "Auto-update is on." : "Auto-update is off.", View = View() };
    }

    private async Task<int> RunExistingUpdater(CancellationToken ct)
    {
        using var host = new SystemUpdateHost(Path.Combine(_stateDir, "update.log"));
        var updater = new AutoUpdater(_cfg.Value.AutoUpdate, _install, _stateDir, host, _keys());
        return await updater.RunAsync(checkNow: true, ct);
    }

    private async Task RefreshFeed(CancellationToken ct)
    {
        string? json;
        try { json = _fetch is not null ? await _fetch(ct) : await FetchFeed(ct); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException) { json = null; }
        if (string.IsNullOrWhiteSpace(json))
        {
            _feedNote = "Could not read the release list.";
            return;
        }
        IReadOnlyList<ServerRelease> releases;
        try { releases = ServerReleaseFeed.Parse(json); }
        catch (System.Text.Json.JsonException) { _feedNote = "Could not read the release list."; return; }
        var latest = releases.Where(r => !r.Prerelease).OrderByDescending(r => r.Version).FirstOrDefault();
        _latestKnown = latest is not null;
        _latestVersion = latest?.Version.ToString();
        _feedNote = null;
    }

    private async Task<string?> FetchFeed(CancellationToken ct)
    {
        var url = _cfg.Value.AutoUpdate.FeedUrl;
        if (string.IsNullOrWhiteSpace(url)) url = new AutoUpdateConfigurations().FeedUrl;
        if (!ServerReleaseFeed.IsAllowedUrl(url)) return null;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("exvs2-server-autoupdate/" + BuildInfo.SemVer);
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return await http.GetStringAsync(url, ct);
    }

    private AutoUpdateState ReadState()
    {
        var path = Path.Combine(_stateDir, "state.json");
        try
        {
            if (!File.Exists(path)) return new AutoUpdateState();
            return System.Text.Json.JsonSerializer.Deserialize<AutoUpdateState>(File.ReadAllText(path)) ?? new AutoUpdateState();
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or IOException) { return new AutoUpdateState(); }
    }

    private (int Online, int Searching, int InMatch, int Matches) SafeActivity()
    {
        try { return _activity(); }
        catch (Exception e) when (e is not OutOfMemoryException) { return (0, 0, 0, 0); }
    }

    private bool TryLock()
    {
        try
        {
            Directory.CreateDirectory(_stateDir);
            _lock = new FileStream(Path.Combine(_stateDir, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException) { return false; }
    }

    private void ReleaseLock()
    {
        try { _lock?.Dispose(); } catch (IOException) { }
        _lock = null;
    }

    private static bool IsUpToDate(string? latest)
    {
        if (!ReleaseVersion.TryParse(latest, out var v)) return false;
        return v <= ReleaseVersion.Current;
    }

    private static string LastResult(AutoUpdateState state, List<OperatorUpdateLogLineDto> lines)
    {
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            if (lines[i].Problem is { } problem) return problem;
            if (lines[i].Text.Contains("up to date", StringComparison.OrdinalIgnoreCase)) return "Up to date.";
            if (lines[i].Text.Contains("UPDATED", StringComparison.Ordinal)) return "Update installed.";
        }
        if (state.History is { Count: > 0 }) return state.History[^1];
        return "No update has run yet.";
    }

    private static DateTime? Later(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a > b ? a : b;

    private static string? Format(DateTime? utc) =>
        utc is { } t ? t.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC" : null;
}
