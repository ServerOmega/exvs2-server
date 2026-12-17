using System.Text.Json;
using ServerInfinite.Matchmaking;

namespace ServerInfinite.Operator;

public sealed class MaintenanceSettings
{
    /// <summary>Daily restart times in the server's local time, "HH:mm". Empty = no scheduled restart.</summary>
    public List<string> RestartTimes { get; set; } = new();
    /// <summary>Days of the week for the scheduled restart (empty = every day), e.g. "Mon", "Thu".</summary>
    public List<string> Days { get; set; } = new();
    /// <summary>Start draining this many minutes before the restart time (new searches stop, battles finish).</summary>
    public int DrainMinutes { get; set; } = 5;
    /// <summary>Restart even if battles are still running after this many minutes of draining.</summary>
    public int MaxDrainMinutes { get; set; } = 15;
    /// <summary>Minutes before a restart or drain when players... (reserved; the message shown to operators).</summary>
    public string Message { get; set; } = "";
}

public sealed record MaintenanceView(bool Draining, string DrainReason, DateTime? DrainSinceUtc, int InMatch, int Searching,
    bool RestartWhenDrained, string? NextRestartLocal, MaintenanceSettings Settings, string? PendingRestart);

/// <summary>
/// [2026-12-17 maintenance] Drain mode, "restart when drained" and the auto-restart scheduler. The scheduler wakes every
/// 15 s on its own timer (never on the match path). Drain state lives in <see cref="MaintenanceGate"/> and is cleared by
/// a restart. Settings: Data/operator-maintenance.json (0600).
/// </summary>
public sealed class MaintenanceService : IDisposable
{
    private readonly string? _path;
    private readonly Func<DateTime> _now;
    private readonly Func<(int InMatch, int Searching)> _counts;
    private readonly Func<string> _restart;
    private readonly OperatorAuditLog? _audit;
    private readonly object _gate = new();
    private readonly System.Threading.Timer? _timer;
    private MaintenanceSettings _settings = new();
    private DateTime? _drainSince;
    private string _drainReason = "";
    private bool _restartWhenDrained;
    private int _drainLimitMinutes;
    private string? _lastScheduled; // "yyyy-MM-dd HH:mm" already handled
    private string? _pendingRestart;

    public MaintenanceService(string? path, Func<(int, int)> counts, Func<string> restart, OperatorAuditLog? audit = null,
        Func<DateTime>? now = null, bool startTimer = true)
    {
        _path = path; _counts = counts; _restart = restart; _audit = audit; _now = now ?? (() => DateTime.Now);
        Load();
        if (startTimer) _timer = new System.Threading.Timer(_ => { try { Tick(); } catch (Exception) { } }, null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
    }

    public MaintenanceSettings Settings { get { lock (_gate) return Clone(_settings); } }

    private static MaintenanceSettings Clone(MaintenanceSettings s) => new()
    {
        RestartTimes = new(s.RestartTimes), Days = new(s.Days), DrainMinutes = s.DrainMinutes, MaxDrainMinutes = s.MaxDrainMinutes, Message = s.Message,
    };

    public MaintenanceView View()
    {
        var (m, s) = SafeCounts();
        lock (_gate)
            return new MaintenanceView(MaintenanceGate.Draining, _drainReason, _drainSince, m, s, _restartWhenDrained, NextRestart()?.ToString("ddd HH:mm"), Clone(_settings), _pendingRestart);
    }

    private (int, int) SafeCounts() { try { return _counts(); } catch (Exception) { return (0, 0); } }

    public void StartDrain(string who, string reason, bool restartWhenDrained, int limitMinutes = 0)
    {
        lock (_gate)
        {
            if (!MaintenanceGate.Draining) _drainSince = _now();
            _drainReason = reason;
            _restartWhenDrained = restartWhenDrained;
            _drainLimitMinutes = limitMinutes;
            MaintenanceGate.Set(true, _settings.Message);
        }
        _audit?.Add(who, restartWhenDrained ? "started drain before restart" : "started drain", "", reason);
    }

    public void StopDrain(string who)
    {
        lock (_gate)
        {
            MaintenanceGate.Set(false);
            _drainSince = null; _drainReason = ""; _restartWhenDrained = false; _drainLimitMinutes = 0;
        }
        _audit?.Add(who, "stopped drain");
    }

    /// <summary>Restart now, or drain first and restart when no battle is running.</summary>
    public string RestartNow(string who, bool drainFirst, int maxDrainMinutes = 15)
    {
        if (drainFirst)
        {
            StartDrain(who, "restart", true, Math.Clamp(maxDrainMinutes, 1, 120));
            Tick();
            return "Draining: new searches are stopped. The server restarts when the running battles finish.";
        }
        _audit?.Add(who, "restarted server");
        return _restart();
    }

    public string? SaveSettings(string who, MaintenanceSettings s)
    {
        var times = new List<string>();
        foreach (var t in s.RestartTimes ?? new())
        {
            var v = (t ?? "").Trim();
            if (v.Length == 0) continue;
            if (!TimeOnly.TryParseExact(v, "HH:mm", out var parsed)) return $"\"{v}\" isn't a time like 05:00.";
            times.Add(parsed.ToString("HH:mm"));
        }
        var days = new List<string>();
        foreach (var d in s.Days ?? new())
        {
            var abbr = (d ?? "").Trim();
            if (abbr.Length < 3 || !Enum.GetNames<DayOfWeek>().Any(n => n.StartsWith(abbr[..3], StringComparison.OrdinalIgnoreCase)))
                return $"\"{d}\" isn't a day like Mon.";
            days.Add(char.ToUpperInvariant(abbr[0]) + abbr.Substring(1, 2).ToLowerInvariant());
        }
        if (s.DrainMinutes is < 0 or > 60) return "Drain minutes must be 0-60.";
        if (s.MaxDrainMinutes is < 1 or > 120) return "Max drain minutes must be 1-120.";
        if ((s.Message ?? "").Length > 200) return "The message can be at most 200 characters.";
        var clean = new MaintenanceSettings { RestartTimes = times.Distinct().OrderBy(x => x).ToList(), Days = days.Distinct().ToList(),
            DrainMinutes = s.DrainMinutes, MaxDrainMinutes = Math.Max(s.MaxDrainMinutes, s.DrainMinutes), Message = (s.Message ?? "").Trim() };
        lock (_gate)
        {
            var old = _settings;
            _settings = clean;
            Save();
            _audit?.Add(who, "changed restart schedule", "",
                $"{Show(old)} -> {Show(clean)}");
        }
        return null;
    }

    private static string Show(MaintenanceSettings s) =>
        $"{(s.RestartTimes.Count == 0 ? "no restarts" : string.Join(",", s.RestartTimes))} {(s.Days.Count == 0 ? "daily" : string.Join(",", s.Days))} drain {s.DrainMinutes}m max {s.MaxDrainMinutes}m";

    private DateTime? NextRestart()
    {
        if (_settings.RestartTimes.Count == 0) return null;
        var now = _now();
        for (var d = 0; d < 8; d++)
        {
            var day = now.Date.AddDays(d);
            if (!DayAllowed(day.DayOfWeek)) continue;
            foreach (var t in _settings.RestartTimes)
            {
                var at = day + TimeOnly.ParseExact(t, "HH:mm").ToTimeSpan();
                if (at > now) return at;
            }
        }
        return null;
    }

    private bool DayAllowed(DayOfWeek d) => _settings.Days.Count == 0 || _settings.Days.Contains(d.ToString()[..3], StringComparer.OrdinalIgnoreCase);

    /// <summary>Scheduler step. Public for tests.</summary>
    public void Tick()
    {
        string? doRestart = null;
        lock (_gate)
        {
            var now = _now();
            // 1. scheduled restart: start draining DrainMinutes before, restart at the time (or when drained, whichever the limit allows)
            if (_settings.RestartTimes.Count > 0 && DayAllowed(now.DayOfWeek))
            {
                foreach (var t in _settings.RestartTimes)
                {
                    var at = now.Date + TimeOnly.ParseExact(t, "HH:mm").ToTimeSpan();
                    var key = at.ToString("yyyy-MM-dd HH:mm");
                    if (_lastScheduled == key) continue;
                    var drainStart = at.AddMinutes(-_settings.DrainMinutes);
                    if (now >= drainStart && now < at.AddMinutes(Math.Max(1, _settings.MaxDrainMinutes)))
                    {
                        if (!MaintenanceGate.Draining || _drainReason != "scheduled restart")
                        {
                            if (!MaintenanceGate.Draining) _drainSince = now;
                            _drainReason = "scheduled restart";
                            _restartWhenDrained = false;
                            MaintenanceGate.Set(true, _settings.Message);
                            _audit?.Add("scheduler", "started drain", "", "scheduled restart at " + t);
                        }
                        var (inMatch, _) = SafeCounts();
                        if (now >= at && (inMatch == 0 || now >= at.AddMinutes(_settings.MaxDrainMinutes - _settings.DrainMinutes)))
                        {
                            _lastScheduled = key;
                            doRestart = "scheduler";
                        }
                    }
                    else if (now >= at.AddMinutes(Math.Max(1, _settings.MaxDrainMinutes))) _lastScheduled = key;
                }
            }
            // 2. "restart when drained" from the button
            if (doRestart is null && _restartWhenDrained && MaintenanceGate.Draining)
            {
                var (inMatch, _) = SafeCounts();
                if (inMatch == 0 || (_drainLimitMinutes > 0 && _drainSince is { } since && now - since >= TimeSpan.FromMinutes(_drainLimitMinutes)))
                {
                    _restartWhenDrained = false;
                    doRestart = "drain";
                }
            }
        }
        if (doRestart is not null)
        {
            _audit?.Add(doRestart == "scheduler" ? "scheduler" : "operator", "restarted server", "", doRestart == "scheduler" ? "scheduled restart" : "after draining");
            lock (_gate) _pendingRestart = _restart();
        }
    }

    private void Load()
    {
        if (_path is null || !File.Exists(_path)) return;
        try { _settings = JsonSerializer.Deserialize<MaintenanceSettings>(File.ReadAllText(_path)) ?? new(); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { _settings = new(); }
    }

    private void Save()
    {
        if (_path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true }));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tmp, _path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose() => _timer?.Dispose();
}
