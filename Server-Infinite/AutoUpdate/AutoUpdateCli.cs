using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using ServerInfinite.Models.Config;

namespace ServerInfinite.AutoUpdate;

/// <summary>
/// [2026-12-13 auto-update] "Server-Infinite auto-update ..." (docs/AUTO-UPDATE.md):
/// <code>
///   auto-update run    [--install-dir DIR] [--state-dir DIR] [--check-now]   timer job: check, stage, install when idle
///   auto-update status [--install-dir DIR] [--state-dir DIR]                 settings, built-in keys, staged / failed versions
///   auto-update verify DIR [--rid linux-x64] [--public-key MFkw...]          check a release folder before uploading it
///   auto-update apply  --install-dir DIR --state-dir DIR                     internal: the swap, started from previous/
///   auto-update rollback-apply --install-dir DIR --state-dir DIR             internal: the web-UI rollback, started from previous-next/
/// </code>
/// </summary>
public static class AutoUpdateCli
{
    public static async Task<int> RunAsync(string[] args)
    {
        var verb = args.Length > 0 ? args[0] : "help";
        string? Opt(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        var install = Path.GetFullPath(Opt("--install-dir") ?? AppContext.BaseDirectory);
        var state = Path.GetFullPath(Opt("--state-dir") ?? AutoUpdater.DefaultStateDir(install));
        try
        {
            switch (verb)
            {
                case "run":
                case "apply":
                case "rollback-apply":
                {
                    var cfg = LoadConfig(install);
                    using var host = new SystemUpdateHost(Path.Combine(state, "update.log"));
                    var u = new AutoUpdater(cfg, install, state, host);
                    if (verb == "apply") return await u.ApplyAsync();
                    if (verb == "rollback-apply") return await u.RollbackApplyAsync();
                    if (!cfg.Enabled) return await u.RunAsync();
                    using var lk = TryLock(state);
                    if (lk is null) { host.Log("another updater run is in progress; exiting"); return AutoUpdater.ExitOk; }
                    return await u.RunAsync(args.Contains("--check-now"));
                }
                case "web-request":
                {
                    var cfg = LoadConfig(install);
                    using var host = new SystemUpdateHost(Path.Combine(state, "update.log"));
                    using var lk = Directory.Exists(state) ? TryLock(state) : null;
                    if (Directory.Exists(state) && lk is null) { host.Log("another updater run is in progress; the web request stays queued"); return AutoUpdater.ExitOk; }
                    return await WebUpdateRequests.RunAsync(new AutoUpdater(cfg, install, state, host), install);
                }
                case "status":
                {
                    var cfg = LoadConfig(install);
                    Console.WriteLine($"install dir      {install}");
                    Console.WriteLine($"state dir        {state}");
                    Console.WriteLine($"running version  {Matchmaking.BuildInfo.Version}");
                    Console.WriteLine($"enabled          {cfg.Enabled}");
                    Console.WriteLine($"channel          {cfg.Channel}");
                    Console.WriteLine($"feed             {cfg.FeedUrl}");
                    Console.WriteLine($"check every      {Math.Max(15, cfg.CheckIntervalMinutes)} min; quiet hours UTC: {(string.IsNullOrWhiteSpace(cfg.QuietHoursUtc) ? "any time" : cfg.QuietHoursUtc)}");
                    Console.WriteLine($"trusted keys     {ReleaseSignature.TrustedKeys.Length}" + string.Concat(ReleaseSignature.TrustedKeys.Select(k => "\n                   " + k[..Math.Min(24, k.Length)] + "...")));
                    var path = Path.Combine(state, "state.json");
                    Console.WriteLine(File.Exists(path) ? File.ReadAllText(path) : "(no state yet)");
                    return 0;
                }
                case "verify":
                {
                    var dir = args.Length > 1 && !args[1].StartsWith("--") ? args[1] : ".";
                    var rid = Opt("--rid") ?? "linux-x64";
                    var keys = Opt("--public-key") is { } pk ? ReleaseSignature.ParseKeys(pk) : ReleaseSignature.TrustedKeys;
                    var name = ServerReleaseFeed.ArchiveName(rid);
                    var bad = ReleasePackage.Verify(dir, name, keys);
                    if (bad is null)
                    {
                        var tmp = Path.Combine(Path.GetTempPath(), "exvs2-verify-" + Guid.NewGuid().ToString("n")[..8]);
                        try
                        {
                            var skipped = new List<string>();
                            bad = ReleasePackage.Extract(Path.Combine(dir, name), ServerReleaseFeed.TopFolder(rid), tmp, skipped);
                            if (bad is null && skipped.Count > 0) bad = "the archive carries configuration/data names: " + string.Join(", ", skipped);
                            if (bad is null)
                            {
                                var vf = Path.Combine(tmp, "BUILD_VERSION");
                                var v = File.Exists(vf) ? File.ReadAllText(vf).Trim() : "";
                                if (ReleaseVersion.TryParse(v, out var rv))
                                {
                                    bad = ReleasePackage.CheckStagedBuild(tmp, rv);
                                    if (bad is null) Console.WriteLine($"OK: {name} {rv}: signature, SHA-256 and contents check out");
                                }
                                else bad = "BUILD_VERSION missing or not a version";
                            }
                        }
                        finally { try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch (IOException) { } }
                    }
                    if (bad is not null) Console.WriteLine("FAILED: " + bad);
                    return bad is null ? 0 : 1;
                }
                default:
                    Console.WriteLine("usage: Server-Infinite auto-update run|status|verify DIR [--install-dir DIR] [--state-dir DIR] (docs/AUTO-UPDATE.md)");
                    return verb == "help" ? 0 : 2;
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("[auto-update] error: " + e.Message);
            return AutoUpdater.ExitError;
        }
    }

    /// <summary>CardServerConfig.AutoUpdate from &lt;install&gt;/Configurations/server.json (defaults when missing).</summary>
    public static AutoUpdateConfigurations LoadConfig(string installDir)
    {
        var path = Path.Combine(installDir, "Configurations", "server.json");
        var cfg = new AutoUpdateConfigurations();
        if (!File.Exists(path)) return cfg;
        var root = new ConfigurationBuilder().AddJsonFile(path, optional: true, reloadOnChange: false).Build();
        root.GetSection(CardServerConfig.CARD_SERVER_SECTION + ":AutoUpdate").Bind(cfg);
        return cfg;
    }

    private static FileStream? TryLock(string stateDir)
    {
        try
        {
            Directory.CreateDirectory(stateDir);
            return new FileStream(Path.Combine(stateDir, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException) { return null; }
    }
}

/// <summary>The real outside world: HTTPS, systemctl, the clock, stdout (journald) plus &lt;state dir&gt;/update.log.</summary>
public sealed class SystemUpdateHost : IUpdateHost, IDisposable
{
    private readonly string _logPath;
    private readonly HttpClient _http;
    private readonly HttpClient _local;

    public SystemUpdateHost(string logPath)
    {
        _logPath = logPath;
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 5 }) { Timeout = TimeSpan.FromMinutes(10) };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("exvs2-server-autoupdate", Matchmaking.BuildInfo.SemVer));
        _local = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
    }

    public DateTime UtcNow => DateTime.UtcNow;
    public Task DelayAsync(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);

    public async Task<string> GetStringAsync(string url, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var r = await _http.SendAsync(req, cts.Token);
        r.EnsureSuccessStatusCode();
        return await r.Content.ReadAsStringAsync(cts.Token);
    }

    public async Task DownloadAsync(string url, string path, long maxBytes, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        using var r = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        r.EnsureSuccessStatusCode();
        if (r.RequestMessage?.RequestUri is { } final && !ServerReleaseFeed.IsAllowedUrl(final.ToString()))
            throw new IOException("download was redirected to a non-https address");
        if (r.Content.Headers.ContentLength is long len && len > maxBytes) throw new IOException($"{Path.GetFileName(path)} is larger than {maxBytes} bytes");
        await using var src = await r.Content.ReadAsStreamAsync(ct);
        await using var dst = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        var buf = new byte[81920]; long total = 0; int n;
        while ((n = await src.ReadAsync(buf, ct)) > 0)
        {
            total += n;
            if (total > maxBytes) throw new IOException($"{Path.GetFileName(path)} is larger than {maxBytes} bytes");
            await dst.WriteAsync(buf.AsMemory(0, n), ct);
        }
    }

    public async Task<StatusSnapshot?> GetStatusAsync(string url, CancellationToken ct)
    {
        if (!AutoUpdater.IsAllowedStatusUrl(url)) return null;
        try
        {
            using var r = await _local.GetAsync(url, ct);
            if (!r.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
            var o = doc.RootElement;
            int I(string n) => o.TryGetProperty(n, out var e) && e.TryGetInt32(out var v) ? v : -1;
            string S(string n) => o.TryGetProperty(n, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "";
            int online = I("online"), searching = I("searching"), inMatch = I("inMatch"), matches = I("matches");
            if (inMatch < 0 || searching < 0) return null;
            return new StatusSnapshot(S("service"), S("version"), online, searching, inMatch, Math.Max(0, matches));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException) { return null; }
    }

    public async Task<bool> ServiceAsync(string verb, string service, CancellationToken ct)
    {
        if (!AutoUpdater.IsValidServiceName(service))
            throw new InvalidOperationException("AutoUpdate.ServiceName is invalid.");
        var psi = new ProcessStartInfo("systemctl") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add(verb);
        if (verb == "is-active") psi.ArgumentList.Add("--quiet");
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(service);
        using var p = Process.Start(psi) ?? throw new IOException("couldn't start systemctl");
        await p.WaitForExitAsync(ct);
        return p.ExitCode == 0;
    }

    public async Task<int> RunApplyAsync(string runnerExe, IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(runnerExe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(runnerExe)! };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new IOException("couldn't start " + runnerExe);
        await p.WaitForExitAsync(ct);
        return p.ExitCode;
    }

    public void Log(string line)
    {
        var text = $"[auto-update] {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z {line}";
        Console.WriteLine(text);
        try { if (Directory.Exists(Path.GetDirectoryName(_logPath))) File.AppendAllText(_logPath, text + "\n"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose() { _http.Dispose(); _local.Dispose(); }
}
