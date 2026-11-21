using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using ServerInfinite.Models.Config;

namespace ServerInfinite.LmHubAdmin;

/// <summary>The resolved command line for a managed hub (absolute paths). Never holds a token, only file paths.</summary>
public sealed record HubLaunch(string Program, IReadOnlyList<string> Args, string WorkingDir);

/// <summary>
/// [exvs2-lobbies 2026-11-19] Runs the LM relay hub (<c>Exvs2LmStandin.Host hub</c>) when <c>LmHub.Managed</c> is on:
/// starts it with the server, restarts it on request (catalog saved) and after it exits on its own (with back-off),
/// stops it with SIGTERM (then kill) when the server stops. No shell is involved; arguments are passed as a list.
/// With Managed off it never starts anything and the standalone hub (e.g. exvs2-hub-seat.service) is untouched.
/// </summary>
public sealed partial class LmHubProcess : IHostedService, IDisposable
{
    private const int LogLines = 40;
    private readonly Func<LmHubConfigurations> _hub;
    private readonly Func<LmBrowserConfigurations> _browser;
    private readonly string _baseDir;
    private readonly ILogger _log;
    private readonly object _gate = new();
    private readonly LinkedList<string> _recent = new();
    private Process? _proc;
    private bool _wanted;
    private int _generation;
    private int _crashes;

    public LmHubProcess(Func<LmHubConfigurations> hub, Func<LmBrowserConfigurations> browser, string baseDir, ILogger<LmHubProcess> log)
    {
        _hub = hub;
        _browser = browser;
        _baseDir = Path.GetFullPath(baseDir);
        _log = log;
    }

    public DateTime? StartedAtUtc { get; private set; }
    public int Restarts { get; private set; }
    public int? LastExitCode { get; private set; }
    public string? LastError { get; private set; }

    public bool Running { get { lock (_gate) return _proc is { HasExited: false }; } }
    public int? Pid { get { lock (_gate) return _proc is { HasExited: false } p ? p.Id : null; } }
    public IReadOnlyList<string> RecentLog { get { lock (_gate) return _recent.ToList(); } }

    // ---------- command line ----------

    public static string Abs(string baseDir, string path) => Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(baseDir, path));

    /// <summary>The hub command line for these settings, or why it can't start (missing program / list / token).</summary>
    public static HubLaunch Build(LmHubConfigurations h, LmBrowserConfigurations b, string baseDir, out string? problem)
    {
        problem = null;
        var program = !string.IsNullOrWhiteSpace(h.Program) ? h.Program.Trim() : (b.RelayProgram ?? "").Trim();
        var lms = (h.LmsFile ?? "").Trim();
        var token = !string.IsNullOrWhiteSpace(h.TokenFile) ? h.TokenFile.Trim() : (b.TokenFile ?? "").Trim();
        var relays = (h.RelaysFile ?? "").Trim();
        var control = !string.IsNullOrWhiteSpace(h.ControlTokenFile) ? h.ControlTokenFile.Trim() : (b.SeatControlTokenFile ?? "").Trim();
        if (program.Length == 0) problem = "Set the hub program (Exvs2LmStandin.Host) or LmBrowser.RelayProgram.";
        else if (!File.Exists(Abs(baseDir, program))) problem = "The hub program doesn't exist: " + program;
        else if (lms.Length == 0) problem = "Set LmHub.LmsFile (the LM list).";
        else if (!File.Exists(Abs(baseDir, lms))) problem = "The LM list doesn't exist yet: " + lms;
        else if (relays.Length == 0 && token.Length == 0) problem = "Set the hub's token file (relay-token FILE) or a relays file.";
        else if (relays.Length > 0 && !File.Exists(Abs(baseDir, relays))) problem = "The relays file doesn't exist: " + relays;
        else if (relays.Length == 0 && !File.Exists(Abs(baseDir, token))) problem = "The hub token file doesn't exist: " + token;
        else if (!IPEndPoint.TryParse((h.Listen ?? "").Trim(), out _)) problem = "Listen must be IP:PORT, e.g. 0.0.0.0:48100.";

        var lmsAbs = lms.Length > 0 ? Abs(baseDir, lms) : "";
        var dir = lmsAbs.Length > 0 ? Path.GetDirectoryName(lmsAbs)! : baseDir;
        var args = new List<string> { "hub", "--listen", (h.Listen ?? "").Trim(), "--lms-file", lmsAbs };
        if (relays.Length > 0) args.AddRange(new[] { "--relays-file", Abs(baseDir, relays) });
        else args.AddRange(new[] { "--token-file", token.Length > 0 ? Abs(baseDir, token) : "" });
        if (control.Length > 0 && !control.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            args.AddRange(new[] { "--control-token-file", Abs(baseDir, control) });
            args.AddRange(new[] { "--seat-hold-s", Math.Clamp(h.SeatHoldSeconds, 0, 3600).ToString() });
        }
        args.AddRange(new[] { "--max-relays", Math.Clamp(h.MaxRelays, 1, 4096).ToString() });
        var seats = (h.SeatStateFile ?? "").Trim();
        args.AddRange(new[] { "--seat-state-file", seats.Equals("none", StringComparison.OrdinalIgnoreCase) ? "none" : seats.Length > 0 ? Abs(baseDir, seats) : Path.Combine(dir, "hub-seats.json") });
        args.AddRange(new[] { "--log-dir", (h.LogDir ?? "").Trim().Length > 0 ? Abs(baseDir, h.LogDir!.Trim()) : dir });
        return new HubLaunch(Abs(baseDir, program.Length > 0 ? program : "."), args, dir);
    }

    // ---------- lifecycle ----------

    public Task StartAsync(CancellationToken ct)
    {
        if (_hub().Managed) Start();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct)
    {
        Stop();
        return Task.CompletedTask;
    }

    /// <summary>Start the hub (no-op if it runs). Returns null or why it didn't start.</summary>
    public string? Start()
    {
        lock (_gate)
        {
            _wanted = true;
            if (_proc is { HasExited: false }) return null;
            var launch = Build(_hub(), _browser(), _baseDir, out var problem);
            if (problem is not null) { LastError = problem; _log.LogWarning("LM hub not started: {Why}", problem); return problem; }
            Directory.CreateDirectory(launch.WorkingDir);
            var psi = new ProcessStartInfo(launch.Program)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = launch.WorkingDir,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            };
            foreach (var a in launch.Args) psi.ArgumentList.Add(a);
            try
            {
                var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
                var gen = ++_generation;
                p.OutputDataReceived += (_, e) => Line(e.Data);
                p.ErrorDataReceived += (_, e) => Line(e.Data);
                p.Exited += (_, _) => Exited(p, gen);
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                _proc = p;
                StartedAtUtc = DateTime.UtcNow;
                LastError = null;
                _log.LogInformation("LM hub started (pid {Pid}, {Lms})", p.Id, launch.Args[4]);
                return null;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                LastError = "Could not start the hub: " + ex.Message;
                _log.LogWarning("LM hub could not start: {Error}", ex.Message);
                return LastError;
            }
        }
    }

    public void Stop()
    {
        Process? p;
        lock (_gate)
        {
            _wanted = false;
            _generation++;
            p = _proc;
            _proc = null;
        }
        if (p is null) return;
        try
        {
            if (!p.HasExited)
            {
                if (!OperatingSystem.IsWindows()) _ = SysKill(p.Id, 15); // SIGTERM: the hub saves its seat state and exits
                if (OperatingSystem.IsWindows() || !p.WaitForExit(5000)) p.Kill(entireProcessTree: true);
                p.WaitForExit(5000);
            }
            lock (_gate) LastExitCode = p.HasExited ? p.ExitCode : null;
            _log.LogInformation("LM hub stopped");
        }
        catch (InvalidOperationException) { }
        finally { p.Dispose(); }
    }

    /// <summary>Stop and start again so the hub reads the LM list and its settings anew.</summary>
    public string? Restart()
    {
        var was = Running;
        Stop();
        var r = Start();
        if (r is null && was) lock (_gate) Restarts++;
        return r;
    }

    private void Exited(Process p, int gen)
    {
        int delay;
        lock (_gate)
        {
            if (gen != _generation || !ReferenceEquals(p, _proc)) return; // stopped on purpose
            try { LastExitCode = p.ExitCode; } catch (InvalidOperationException) { }
            _proc = null;
            LastError = $"The hub exited (code {LastExitCode}).";
            var baseDelay = Math.Clamp(_hub().RestartDelaySeconds, 0, 300);
            if (!_wanted || baseDelay == 0) return;
            delay = (int)Math.Min(300, baseDelay * Math.Pow(2, Math.Min(_crashes, 6)));
            _crashes++;
        }
        _log.LogWarning("LM hub exited with code {Code}; starting it again in {Delay} s", LastExitCode, delay);
        _ = Task.Delay(TimeSpan.FromSeconds(delay)).ContinueWith(_ =>
        {
            lock (_gate) if (!_wanted || gen != _generation) return;
            if (Start() is null)
                lock (_gate) Restarts++;
        }, TaskScheduler.Default);
    }

    private void Line(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        var safe = MaskTokens(StripAnsi(line.TrimEnd()));
        if (safe.Length > 300) safe = safe[..300] + "…";
        lock (_gate)
        {
            _recent.AddLast(safe);
            while (_recent.Count > LogLines) _recent.RemoveFirst();
            if (safe.Contains("listening", StringComparison.OrdinalIgnoreCase)) _crashes = 0;
        }
        _log.LogInformation("[hub] {Line}", safe);
    }

    /// <summary>The hub never prints tokens or codes; long token-like runs are masked anyway before anyone sees a line.</summary>
    public static string MaskTokens(string s) => TokenLike().Replace(s, "••••");

    private static string StripAnsi(string s) => Ansi().Replace(s, "");

    [GeneratedRegex(@"[A-Za-z0-9+/_=-]{32,}")]
    private static partial Regex TokenLike();

    [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]")]
    private static partial Regex Ansi();

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int SysKill(int pid, int sig);

    public void Dispose() => Stop();
}
