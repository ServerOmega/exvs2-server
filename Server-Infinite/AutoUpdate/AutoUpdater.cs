using System.Security.Cryptography;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ServerInfinite.Models.Config;

namespace ServerInfinite.AutoUpdate;

/// <summary>What the updater reads from the matchmaker's GET /status.</summary>
public sealed record StatusSnapshot(string Service, string Version, int Online, int Searching, int InMatch, int Matches);

/// <summary>Everything the updater does to the outside world, so the tests can run it without a network or systemd.</summary>
public interface IUpdateHost
{
    DateTime UtcNow { get; }
    Task DelayAsync(TimeSpan delay, CancellationToken ct);
    Task<string> GetStringAsync(string url, CancellationToken ct);
    Task DownloadAsync(string url, string path, long maxBytes, CancellationToken ct);
    /// <summary>null when the status address doesn't answer 200 with a readable reply.</summary>
    Task<StatusSnapshot?> GetStatusAsync(string url, CancellationToken ct);
    /// <summary>systemctl &lt;verb&gt; &lt;service&gt; (stop, start, is-active): true when it exits 0.</summary>
    Task<bool> ServiceAsync(string verb, string service, CancellationToken ct);
    /// <summary>Starts <c>&lt;runner&gt; auto-update apply ...</c> from the previous-build copy and waits for its exit code.</summary>
    Task<int> RunApplyAsync(string runnerExe, IReadOnlyList<string> args, CancellationToken ct);
    void Log(string line);
}

/// <summary>The updater's memory between timer runs: &lt;state dir&gt;/state.json.</summary>
public sealed class AutoUpdateState
{
    [JsonPropertyName("lastCheckUtc")] public DateTime? LastCheckUtc { get; set; }
    [JsonPropertyName("pending")] public PendingUpdate? Pending { get; set; }
    /// <summary>Versions that failed their health check here and were reverted: never offered again (a newer one is).</summary>
    [JsonPropertyName("failed")] public List<string> Failed { get; set; } = new();
    [JsonPropertyName("history")] public List<string> History { get; set; } = new();
    /// <summary>Set while files are being swapped; if a run finds it (power loss, kill), the swap is undone first.</summary>
    [JsonPropertyName("swap")] public SwapJournal? Swap { get; set; }
}

public sealed class PendingUpdate
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("tag")] public string Tag { get; set; } = "";
    [JsonPropertyName("staged")] public string Staged { get; set; } = "";
    [JsonPropertyName("stagedAtUtc")] public DateTime StagedAtUtc { get; set; }
}

public sealed class SwapJournal
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("from")] public string From { get; set; } = "";
    /// <summary>Files the new build writes into the install folder ('/'-separated, relative).</summary>
    [JsonPropertyName("written")] public List<string> Written { get; set; } = new();
    /// <summary>The subset of <see cref="Written"/> that didn't exist before (removed again on revert).</summary>
    [JsonPropertyName("created")] public List<string> Created { get; set; } = new();
}

/// <summary>
/// [2026-12-13 auto-update] The opt-in matchmaker updater (docs/AUTO-UPDATE.md). It never runs inside the server: the
/// exvs2-mm-update.timer starts <c>Server-Infinite auto-update run</c> as a short root job every few minutes.
/// <list type="number">
/// <item>Check the release feed (every CheckIntervalMinutes), pick the newest release for the channel that is strictly
/// newer than this build (never a downgrade), download it to &lt;state dir&gt;/staging, verify SHA256SUMS.sig against the
/// keys built into this program, then the archive hash, and unpack the program files.</item>
/// <item>Wait for the quiet hours (if set) and an idle gap on /status (no match, nobody searching).</item>
/// <item>Copy the current program files to &lt;state dir&gt;/previous and run the swap from that copy, so the files of the
/// process doing the swap never change under it.</item>
/// <item>Stop the service, move the new files in (one rename each), start it, and require /status to answer with the new
/// version within HealthTimeoutSeconds; otherwise put the previous files back and restart.</item>
/// </list>
/// Configuration and data (<see cref="ReleasePackage.IsProtected"/>) are never written, moved or deleted.
/// </summary>
public sealed class AutoUpdater
{
    private readonly AutoUpdateConfigurations _cfg;
    private readonly IUpdateHost _host;
    private readonly IReadOnlyList<string> _keys;
    private readonly ReleaseVersion _current;
    private readonly string? _rid;

    public string InstallDir { get; }
    public string StateDir { get; }
    public string StatePath => Path.Combine(StateDir, "state.json");
    public string PreviousDir => Path.Combine(StateDir, "previous");
    public string StagingRoot => Path.Combine(StateDir, "staging");

    /// <summary>Poll spacing for the idle and health checks (the /status reply is cached for 5 s anyway).</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>After the first good health answer, the new build must still be up this much later.</summary>
    public TimeSpan StableFor { get; init; } = TimeSpan.FromSeconds(15);

    public const int ExitOk = 0, ExitError = 1, ExitReverted = 3;

    public AutoUpdater(AutoUpdateConfigurations cfg, string installDir, string stateDir, IUpdateHost host,
        IReadOnlyList<string>? keys = null, ReleaseVersion? current = null, string? rid = null)
    {
        _cfg = cfg;
        _host = host;
        _keys = keys ?? ReleaseSignature.TrustedKeys;
        _current = current ?? ReleaseVersion.Current;
        _rid = rid ?? ServerReleaseFeed.CurrentRid();
        InstallDir = Path.GetFullPath(installDir);
        StateDir = Path.GetFullPath(stateDir);
    }

    public static string DefaultStateDir(string installDir) => Path.GetFullPath(installDir).TrimEnd('/', '\\') + "-update";

    private static readonly Regex ServiceNameRx = new("^[A-Za-z0-9_.-]+$", RegexOptions.Compiled);

    /// <summary>Strict systemd unit name: letters, digits, _, ., -; no leading dash (never a systemctl option).</summary>
    public static bool IsValidServiceName(string? name)
    {
        var s = (name ?? "").Trim();
        return s.Length is >= 1 and <= 128 && !s.StartsWith('-') && ServiceNameRx.IsMatch(s);
    }

    /// <summary>StatusUrl must point to a loopback IP (127.0.0.1 / ::1) over http or https.</summary>
    public static bool IsAllowedStatusUrl(string? url)
    {
        if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var u)) return false;
        if (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) return false;
        if (u.UserInfo.Length > 0) return false;
        return IPAddress.TryParse(u.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip);
    }

    private string StatusUrl => string.IsNullOrWhiteSpace(_cfg.StatusUrl) ? AutoUpdateConfigurations.DefaultStatusUrl : _cfg.StatusUrl.Trim();
    private string Service => string.IsNullOrWhiteSpace(_cfg.ServiceName) ? "exvs2-mm" : _cfg.ServiceName.Trim();
    private void Log(string m) => _host.Log(m);

    private async Task<StatusSnapshot?> ReadStatusAsync(CancellationToken ct)
    {
        var url = StatusUrl;
        if (!IsAllowedStatusUrl(url))
        {
            Log("StatusUrl must be a loopback address (127.0.0.1 or ::1): " + url);
            return null;
        }
        return await _host.GetStatusAsync(url, ct);
    }

    private Task<bool> RunServiceAsync(string verb, CancellationToken ct)
    {
        var svc = Service;
        if (!IsValidServiceName(svc))
        {
            Log("AutoUpdate.ServiceName is invalid: " + svc);
            return Task.FromResult(false);
        }
        return _host.ServiceAsync(verb, svc, ct);
    }

    // ------------------------------------------------------------------ state

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public AutoUpdateState LoadState()
    {
        try { return File.Exists(StatePath) ? JsonSerializer.Deserialize<AutoUpdateState>(File.ReadAllText(StatePath)) ?? new() : new(); }
        catch (Exception e) when (e is JsonException or IOException) { Log("state.json unreadable (" + e.Message + "); starting fresh"); return new(); }
    }

    public void SaveState(AutoUpdateState s)
    {
        Directory.CreateDirectory(StateDir);
        var tmp = StatePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(s, Json));
        File.Move(tmp, StatePath, overwrite: true);
    }

    // ------------------------------------------------------------------ run (timer entry point)

    public async Task<int> RunAsync(bool checkNow = false, CancellationToken ct = default)
    {
        if (!_cfg.Enabled) { Log("disabled (CardServerConfig.AutoUpdate.Enabled is false); nothing to do"); return ExitOk; }
        if (_keys.Count == 0) { Log(ReleaseSignature.NoKeyMessage); return ExitError; }
        if (_rid is null) { Log("auto-update only runs on a Linux x64/arm64 server"); return ExitError; }
        Directory.CreateDirectory(StateDir);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(StateDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var st = LoadState();
        if (st.Swap is not null)
        {
            Log($"found an unfinished swap to {st.Swap.Version} (interrupted run); putting the previous build back first");
            await RevertAsync(st, st.Swap, "interrupted swap", ct);
            return ExitReverted;
        }

        if (st.Pending is not null && (!ReleaseVersion.TryParse(st.Pending.Version, out var pv) || pv <= _current || !Directory.Exists(st.Pending.Staged)))
        {
            Log($"dropping staged {st.Pending.Version}: this build is already {_current} or the staged files are gone");
            DeleteQuietly(StagingRoot);
            st.Pending = null;
            SaveState(st);
        }

        var interval = TimeSpan.FromMinutes(Math.Max(15, _cfg.CheckIntervalMinutes));
        if (st.Pending is null && (checkNow || st.LastCheckUtc is null || _host.UtcNow - st.LastCheckUtc.Value >= interval))
        {
            st.LastCheckUtc = _host.UtcNow;
            st.Pending = await CheckAndStageAsync(st, ct);
            SaveState(st);
        }
        if (st.Pending is null) return ExitOk;

        if (!InQuietHours(_cfg.QuietHoursUtc, _host.UtcNow))
        {
            Log($"{st.Pending.Version} is staged; waiting for the quiet hours ({_cfg.QuietHoursUtc} UTC)");
            return ExitOk;
        }
        if (!await WaitForIdleAsync(ct)) return ExitOk;

        if (!PreparePrevious()) return ExitError;
        var runner = Path.Combine(PreviousDir, "Server-Infinite");
        Log($"server is idle: installing {st.Pending.Version} (running {_current}); the swap runs from {runner}");
        return await _host.RunApplyAsync(runner, new[] { "auto-update", "apply", "--install-dir", InstallDir, "--state-dir", StateDir }, ct);
    }

    // ------------------------------------------------------------------ check + stage

    private async Task<PendingUpdate?> CheckAndStageAsync(AutoUpdateState st, CancellationToken ct)
    {
        var feed = string.IsNullOrWhiteSpace(_cfg.FeedUrl) ? new AutoUpdateConfigurations().FeedUrl : _cfg.FeedUrl.Trim();
        if (!ServerReleaseFeed.IsAllowedUrl(feed)) { Log("FeedUrl must be https (http only to localhost): " + feed); return null; }
        IReadOnlyList<ServerRelease> releases;
        try { releases = ServerReleaseFeed.Parse(await _host.GetStringAsync(feed, ct)); }
        catch (Exception e) when (e is not OperationCanceledException) { Log("release feed check failed: " + e.Message); return null; }

        var pick = ServerReleaseFeed.Pick(releases, _cfg.Channel, _current, _rid!, st.Failed);
        if (pick is null)
        {
            var newest = releases.Where(r => ServerReleaseFeed.ChannelAllows(_cfg.Channel, r.Prerelease)).OrderByDescending(r => r.Version).FirstOrDefault();
            if (newest is not null && newest.Version > _current && st.Failed.Contains(newest.Version.ToString()))
                Log($"up to date: running {_current}; {newest.Version} failed its health check here before, so it is skipped");
            else if (newest is not null && newest.Version > _current)
                Log($"up to date: running {_current}; {newest.Version} has no signed {ServerReleaseFeed.ArchiveName(_rid!)} + SHA256SUMS(.sig) yet");
            else
                Log($"up to date: running {_current}, newest {_cfg.Channel} release is {newest?.Version.ToString() ?? "none"} (never downgrades)");
            return null;
        }

        var dir = Path.Combine(StagingRoot, pick.Version.ToString());
        DeleteQuietly(StagingRoot);
        Directory.CreateDirectory(dir);
        var archiveName = ServerReleaseFeed.ArchiveName(_rid!);
        try
        {
            foreach (var name in new[] { ReleaseSignature.SumsName, ReleaseSignature.SigName, archiveName })
            {
                var asset = pick.Assets.First(a => a.Name == name);
                if (!ServerReleaseFeed.IsAllowedUrl(asset.Url)) { Log($"REJECTED {pick.Tag}: {name} isn't an https address"); DeleteQuietly(StagingRoot); return null; }
                long cap = name == archiveName ? 512L << 20 : 64 * 1024;
                await _host.DownloadAsync(asset.Url, Path.Combine(dir, name), cap, ct);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log($"download of {pick.Tag} failed: {e.Message}; will try again at the next check");
            DeleteQuietly(StagingRoot);
            return null;
        }

        var bad = ReleasePackage.Verify(dir, archiveName, _keys);
        if (bad is not null) { Log($"REJECTED {pick.Tag}: {bad}. Nothing was installed."); DeleteQuietly(StagingRoot); return null; }
        Log($"{pick.Tag}: signature and SHA-256 verified");

        var build = Path.Combine(dir, "build");
        var skipped = new List<string>();
        bad = ReleasePackage.Extract(Path.Combine(dir, archiveName), ServerReleaseFeed.TopFolder(_rid!), build, skipped)
              ?? ReleasePackage.CheckStagedBuild(build, pick.Version);
        if (bad is not null) { Log($"REJECTED {pick.Tag}: {bad}. Nothing was installed."); DeleteQuietly(StagingRoot); return null; }
        if (skipped.Count > 0) Log("the package carried configuration/data names, not unpacked: " + string.Join(", ", skipped));
        File.Delete(Path.Combine(dir, archiveName));
        Log($"staged {pick.Version} ({ReleasePackage.ListFiles(build).Count} files) in {build}");
        return new PendingUpdate { Version = pick.Version.ToString(), Tag = pick.Tag, Staged = build, StagedAtUtc = _host.UtcNow };
    }

    // ------------------------------------------------------------------ idle / quiet hours

    public static bool IsIdle(StatusSnapshot s, bool requireNoSearching) =>
        s.InMatch == 0 && s.Matches == 0 && (!requireNoSearching || s.Searching == 0);

    /// <summary>True when <paramref name="window"/> is blank or "HH:mm-HH:mm" (UTC, may wrap midnight) contains now.
    /// An unreadable window counts as closed, so a typo never installs at a busy time.</summary>
    public static bool InQuietHours(string? window, DateTime utcNow)
    {
        if (string.IsNullOrWhiteSpace(window)) return true;
        var parts = window.Split('-', StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !TimeSpan.TryParse(parts[0], out var a) || !TimeSpan.TryParse(parts[1], out var b)) return false;
        var t = utcNow.TimeOfDay;
        return a <= b ? t >= a && t < b : t >= a || t < b;
    }

    /// <summary>Polls /status until it has looked idle for IdleSeconds in a row, at most MaxWaitMinutes.</summary>
    public async Task<bool> WaitForIdleAsync(CancellationToken ct)
    {
        var need = TimeSpan.FromSeconds(Math.Max(15, _cfg.IdleSeconds));
        var deadline = _host.UtcNow + TimeSpan.FromMinutes(Math.Clamp(_cfg.MaxWaitMinutes, 0, 60));
        DateTime? idleSince = null;
        StatusSnapshot? last = null;
        while (true)
        {
            var s = await ReadStatusAsync(ct);
            if (s is null) { Log($"can't read {StatusUrl}; not installing (is Status.PublicStatus on?)"); return false; }
            last = s;
            if (IsIdle(s, _cfg.RequireNoSearching)) { idleSince ??= _host.UtcNow; if (_host.UtcNow - idleSince.Value >= need) return true; }
            else idleSince = null;
            if (_host.UtcNow >= deadline) break;
            await _host.DelayAsync(PollInterval, ct);
        }
        Log($"waiting: server busy (in match {last!.InMatch}, matches {last.Matches}, searching {last.Searching}, online {last.Online}); will retry at the next timer run");
        return false;
    }

    // ------------------------------------------------------------------ previous copy

    /// <summary>Copies every program file of the install (everything but configuration and data) to previous/.</summary>
    public bool PreparePrevious()
    {
        var tmp = PreviousDir + ".new";
        try
        {
            DeleteQuietly(tmp);
            Directory.CreateDirectory(tmp);
            int n = 0;
            var stateRel = Path.GetRelativePath(InstallDir, StateDir).Replace('\\', '/');
            var stateInside = !stateRel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(stateRel);
            foreach (var rel in ReleasePackage.ListFiles(InstallDir))
            {
                if (ReleasePackage.IsProtected(rel)) continue;
                if (stateInside && (rel == stateRel || rel.StartsWith(stateRel + "/", StringComparison.Ordinal))) continue;
                var dst = Path.Combine(tmp, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(Path.Combine(InstallDir, rel), dst, overwrite: true);
                n++;
            }
            if (!File.Exists(Path.Combine(tmp, "Server-Infinite"))) { Log("no Server-Infinite program in " + InstallDir + "; not updating"); return false; }
            DeleteQuietly(PreviousDir);
            Directory.Move(tmp, PreviousDir);
            Log($"kept the current build ({_current}, {n} files) in {PreviousDir}");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log("couldn't copy the current build to previous/: " + e.Message + "; not updating");
            return false;
        }
    }


    /// <summary>[2026-12-17 web updates] Runs the swap from the kept copy, like the timer does.</summary>
    public Task<int> RunApplyFromAsync(string runner, CancellationToken ct = default) =>
        _host.RunApplyAsync(runner, new[] { "auto-update", "apply", "--install-dir", InstallDir, "--state-dir", StateDir }, ct);

    /// <summary>
    /// [2026-12-17 web updates] Puts the build kept in previous/ (the one before the last update) back. The build being
    /// replaced is kept in previous-next/ first; if the old build doesn't come back healthy, it is put back again.
    /// After a good rollback the two copies swap, so pressing rollback again goes forward to the newer build.
    /// Configuration and data are never touched.
    /// [2026-12-20 rollback restart] Like apply, the file swap runs from a copy (previous-next/Server-Infinite
    /// auto-update rollback-apply), never from the install folder: the web-request helper is the install's own
    /// Server-Infinite, and copying over a running executable fails (Linux ETXTBSY), which used to leave exvs2-mm stopped.
    /// </summary>
    public async Task<(bool Ok, string Message)> RollbackToPreviousAsync(CancellationToken ct = default)
    {
        var st = LoadState();
        if (st.Swap is not null) return (false, "An earlier update didn't finish. Run the updater once to repair it.");
        if (!File.Exists(Path.Combine(PreviousDir, "Server-Infinite"))) return (false, "There is no previous build to go back to.");
        if (!IsValidServiceName(Service)) return (false, "AutoUpdate.ServiceName is invalid.");
        if (ReadPreviousVersion() is not { } prevVersion) return (false, "The previous build's version couldn't be read, so nothing was changed.");

        var s = await ReadStatusAsync(ct);
        if (s is null || !IsIdle(s, false)) return (false, "A battle is still running. Drain first, then try again.");

        try
        {
            DeleteQuietly(NextDir);
            Directory.CreateDirectory(NextDir);
            foreach (var rel in CurrentProgramFiles())
            {
                var dst = Path.Combine(NextDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(Path.Combine(InstallDir, rel), dst, overwrite: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log("rollback: couldn't keep a copy of the current build: " + e.Message);
            return (false, "Couldn't keep a copy of the current build, so nothing was changed.");
        }
        var runner = Path.Combine(NextDir, "Server-Infinite");
        if (!File.Exists(runner)) return (false, "No Server-Infinite program in the install folder, so nothing was changed.");

        Log("ROLLBACK requested from the web UI: " + _current + " -> " + prevVersion + "; the swap runs from " + runner);
        int code = ExitError;
        try
        {
            code = await _host.RunApplyAsync(runner, new[] { "auto-update", "rollback-apply", "--install-dir", InstallDir, "--state-dir", StateDir }, ct);
        }
        finally
        {
            // whatever happened to the swap process, never leave the matchmaker stopped
            if (code != ExitOk && !await RunServiceAsync("is-active", CancellationToken.None))
            {
                Log("rollback: " + Service + " isn't running after the swap (exit " + code + "); starting it");
                await RunServiceAsync("start", CancellationToken.None);
            }
        }
        if (code == ExitReverted)
            return (false, "The previous build (" + prevVersion + ") didn't start correctly, so " + _current + " was put back.");
        if (code != ExitOk)
            return (false, "Couldn't put the previous build back, so " + _current + " was kept and restarted. See update.log.");
        DeleteQuietly(PreviousDir);
        Directory.Move(NextDir, PreviousDir);
        return (true, "Went back to " + prevVersion + ". Press rollback again to return to " + _current + ".");
    }

    /// <summary>
    /// [2026-12-20 rollback restart] The rollback swap, started by <see cref="RollbackToPreviousAsync"/> from
    /// previous-next/ (a copy of the running build). Stops the service, puts previous/ in place (temp file + rename),
    /// starts it and checks its health; on any failure the build in previous-next/ is put back. The service is always
    /// started again. Exit: <see cref="ExitOk"/>, <see cref="ExitReverted"/> (previous build unhealthy, current put
    /// back) or <see cref="ExitError"/> (the files couldn't be swapped, current put back).
    /// </summary>
    public async Task<int> RollbackApplyAsync(CancellationToken ct = default)
    {
        if (!IsValidServiceName(Service)) { Log("rollback: AutoUpdate.ServiceName is invalid: " + Service); return ExitError; }
        if (ReadPreviousVersion() is not { } prevVersion) { Log("rollback: previous/ has no readable BUILD_VERSION; nothing changed"); return ExitError; }
        if (!File.Exists(Path.Combine(NextDir, "Server-Infinite"))) { Log("rollback: previous-next/ is missing; nothing changed"); return ExitError; }
        var st = LoadState();
        var prevFiles = ReleasePackage.ListFiles(PreviousDir).Where(f => !ReleasePackage.IsProtected(f)).ToList();
        var currentFiles = CurrentProgramFiles();

        await RunServiceAsync("stop", ct);
        var started = false;
        try
        {
            try { RestoreFrom(PreviousDir, prevFiles, currentFiles); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log("rollback copy failed: " + e.Message + "; putting " + _current + " back");
                PutBack(currentFiles, prevFiles);
                await RunServiceAsync("start", ct);
                started = true;
                AddHistory(st, " rollback " + _current + " -> " + prevVersion + " FAILED (copy), kept " + _current);
                return ExitError;
            }
            await RunServiceAsync("start", ct);
            started = true;
            if (!await HealthyAsync(prevVersion, ct))
            {
                Log("rollback: " + prevVersion + " didn't come back healthy; putting " + _current + " back");
                await RunServiceAsync("stop", ct);
                started = false;
                PutBack(currentFiles, prevFiles);
                await RunServiceAsync("start", ct);
                started = true;
                AddHistory(st, " rollback " + _current + " -> " + prevVersion + " FAILED, kept " + _current);
                return ExitReverted;
            }
            AddHistory(st, " rollback " + _current + " -> " + prevVersion + " (from the web UI)");
            Log("ROLLED BACK " + _current + " -> " + prevVersion);
            return ExitOk;
        }
        finally
        {
            if (!started) await RunServiceAsync("start", CancellationToken.None);
        }

        void PutBack(List<string> files, List<string> removeExtra)
        {
            try { RestoreFrom(NextDir, files, removeExtra); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log("rollback: couldn't put every file of " + _current + " back: " + e.Message); }
        }
    }

    private string NextDir => Path.Combine(StateDir, "previous-next");

    private ReleaseVersion? ReadPreviousVersion()
    {
        var vf = Path.Combine(PreviousDir, "BUILD_VERSION");
        var text = File.Exists(vf) ? File.ReadLines(vf).FirstOrDefault()?.Trim() ?? "" : "";
        return ReleaseVersion.TryParse(text, out var v) ? v : null;
    }

    /// <summary>Program files of the install: no configuration/data and nothing under the state folder.</summary>
    private bool IsSkipped(string rel)
    {
        if (ReleasePackage.IsProtected(rel)) return true;
        var stateRel = Path.GetRelativePath(InstallDir, StateDir).Replace('\\', '/');
        var stateInside = !stateRel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(stateRel);
        return stateInside && (rel == stateRel || rel.StartsWith(stateRel + "/", StringComparison.Ordinal));
    }

    private List<string> CurrentProgramFiles() => ReleasePackage.ListFiles(InstallDir).Where(f => !IsSkipped(f)).ToList();

    /// <summary>Makes the install's program files those of <paramref name="dir"/>. Throws on the first file that can't be replaced.</summary>
    private void RestoreFrom(string dir, List<string> files, List<string> removeExtra)
    {
        var keep = new HashSet<string>(files, StringComparer.Ordinal);
        foreach (var rel in removeExtra.Where(f => !keep.Contains(f) && !IsSkipped(f)))
            try { File.Delete(Path.Combine(InstallDir, rel)); } catch (IOException) { }
        foreach (var rel in files)
            ReplaceFile(Path.Combine(dir, rel), Path.Combine(InstallDir, rel));
    }

    /// <summary>Copies to a temp file next to <paramref name="dst"/> and renames it over: a file that is running or mapped
    /// keeps its old contents (and is never truncated) and the folder never holds a half-written file.</summary>
    private static void ReplaceFile(string src, string dst)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        var tmp = dst + ".exvs2-update.tmp";
        try
        {
            File.Copy(src, tmp, overwrite: true);
            File.Move(tmp, dst, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private void AddHistory(AutoUpdateState st, string what)
    {
        st.History.Add(_host.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ") + what);
        SaveState(st);
    }
    // ------------------------------------------------------------------ apply (runs from previous/)

    public async Task<int> ApplyAsync(CancellationToken ct = default)
    {
        if (!IsValidServiceName(Service)) { Log("AutoUpdate.ServiceName is invalid: " + Service); return ExitError; }
        var st = LoadState();
        var p = st.Pending;
        if (p is null) { Log("apply: nothing staged"); return ExitOk; }
        if (!ReleaseVersion.TryParse(p.Version, out var target) || target <= _current)
        {
            Log($"apply: refusing {p.Version}: not newer than {_current} (never downgrades)");
            st.Pending = null; SaveState(st); return ExitError;
        }
        var bad = ReleasePackage.CheckStagedBuild(p.Staged, target);
        if (bad is not null) { Log("apply: " + bad); st.Pending = null; SaveState(st); return ExitError; }
        if (!File.Exists(Path.Combine(PreviousDir, "Server-Infinite"))) { Log("apply: previous/ is missing; not updating"); return ExitError; }

        var s = await ReadStatusAsync(ct);
        if (s is null || !IsIdle(s, _cfg.RequireNoSearching)) { Log("apply: the server got busy again; will retry at the next timer run"); return ExitOk; }

        var files = ReleasePackage.ListFiles(p.Staged).Where(f => !ReleasePackage.IsProtected(f)).ToList();
        var journal = new SwapJournal
        {
            Version = target.ToString(), From = _current.ToString(), Written = files,
            Created = files.Where(f => !File.Exists(Path.Combine(InstallDir, f))).ToList(),
        };
        var configBefore = HashProtectedFiles();
        st.Swap = journal;
        SaveState(st);

        Log($"stopping {Service}");
        if (!await RunServiceAsync("stop", ct)) Log($"systemctl stop {Service} reported an error; continuing with the swap");
        try
        {
            foreach (var rel in files)
            {
                var dst = Path.Combine(InstallDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Move(Path.Combine(p.Staged, rel), dst, overwrite: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log("swap failed: " + e.Message);
            return await RevertAsync(st, journal, "swap failed", ct);
        }
        Log($"swapped {files.Count} program files ({journal.Created.Count} new); configuration and data untouched");
        if (!HashProtectedFiles().SequenceEqual(configBefore)) Log("WARNING: a configuration file changed during the swap (not by the updater)");

        Log($"starting {Service}; waiting up to {_cfg.HealthTimeoutSeconds} s for /status to report {target}");
        await RunServiceAsync("start", ct);
        if (!await HealthyAsync(target, ct)) return await RevertAsync(st, journal, "health check failed", ct);

        st.Swap = null;
        st.Pending = null;
        st.History.Add($"{_host.UtcNow:yyyy-MM-ddTHH:mm:ssZ} {journal.From} -> {journal.Version}");
        SaveState(st);
        DeleteQuietly(StagingRoot);
        Log($"UPDATED {journal.From} -> {journal.Version}; the previous build stays in {PreviousDir}");
        return ExitOk;
    }

    private async Task<bool> HealthyAsync(ReleaseVersion want, CancellationToken ct)
    {
        var deadline = _host.UtcNow + TimeSpan.FromSeconds(Math.Clamp(_cfg.HealthTimeoutSeconds, 10, 900));
        string seen = "no answer";
        while (true)
        {
            var s = await ReadStatusAsync(ct);
            if (s is not null) seen = "version " + s.Version;
            // a custom Status.Version that isn't a version number can't be compared: then an answering, active service counts
            if (s is not null && (!ReleaseVersion.TryParse(s.Version, out var v) || v.CompareTo(want) == 0)
                && await RunServiceAsync("is-active", ct))
            {
                await _host.DelayAsync(StableFor, ct);
                var again = await ReadStatusAsync(ct);
                if (again is not null && await RunServiceAsync("is-active", ct)) { Log($"health check passed: /status reports {s.Version}"); return true; }
                seen = "stopped answering after the first good reply";
            }
            if (_host.UtcNow >= deadline) break;
            await _host.DelayAsync(PollInterval, ct);
        }
        Log($"health check FAILED: /status never reported {want} with the service active ({seen})");
        return false;
    }

    private async Task<int> RevertAsync(AutoUpdateState st, SwapJournal j, string why, CancellationToken ct)
    {
        Log($"REVERTING {j.Version} -> {j.From} ({why})");
        await RunServiceAsync("stop", ct);
        int restored = 0, removed = 0, problems = 0;
        var created = new HashSet<string>(j.Created, StringComparer.Ordinal);
        foreach (var rel in j.Written)
        {
            if (ReleasePackage.IsProtected(rel)) continue;
            var dst = Path.Combine(InstallDir, rel);
            try
            {
                if (created.Contains(rel)) { if (File.Exists(dst)) { File.Delete(dst); removed++; } }
                else
                {
                    var src = Path.Combine(PreviousDir, rel);
                    if (File.Exists(src)) { ReplaceFile(src, dst); restored++; }
                    else { problems++; Log("  previous copy missing for " + rel); }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { problems++; Log($"  couldn't restore {rel}: {e.Message}"); }
        }
        if (!st.Failed.Contains(j.Version)) st.Failed.Add(j.Version);
        st.Swap = null;
        st.Pending = null;
        st.History.Add($"{_host.UtcNow:yyyy-MM-ddTHH:mm:ssZ} {j.From} -> {j.Version} REVERTED ({why})");
        SaveState(st);
        DeleteQuietly(StagingRoot);
        Log($"restored {restored} files, removed {removed} new ones{(problems > 0 ? $", {problems} problems" : "")}; starting {Service} again");
        await RunServiceAsync("start", ct);
        if (ReleaseVersion.TryParse(j.From, out var from) && await HealthyAsync(from, ct))
            Log($"REVERTED to {j.From}; {j.Version} won't be tried again (a newer release will)");
        else
            Log($"REVERT WARNING: {Service} didn't come back healthy on {j.From}; check journalctl -u {Service}");
        return ExitReverted;
    }

    /// <summary>SHA-256 of every configuration file the operator owns (Configurations/*, appsettings*.json).</summary>
    private List<string> HashProtectedFiles()
    {
        var list = new List<string>();
        var cfgDir = Path.Combine(InstallDir, "Configurations");
        var files = (Directory.Exists(cfgDir) ? Directory.EnumerateFiles(cfgDir) : Enumerable.Empty<string>())
            .Concat(Directory.EnumerateFiles(InstallDir, "appsettings*.json")).OrderBy(f => f, StringComparer.Ordinal);
        foreach (var f in files)
        {
            try { list.Add(f + " " + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))); }
            catch (IOException) { list.Add(f + " ?"); }
        }
        return list;
    }

    private static void DeleteQuietly(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
