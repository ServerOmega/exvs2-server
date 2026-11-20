using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.LmHubAdmin;

/// <summary>
/// [exvs2-lobbies 2026-11-19] The operator's LM page (docs/LM-HUB.md): edit the relay hub's LM catalog (lms.json:
/// add / change / remove / switch off / default), apply it to the hub (managed: restart it; standalone: run the
/// configured RestartCommand or say "restart the hub"), and edit the LmBrowser / LmHub settings in server.json.
/// Callers must check <see cref="OperatorAccess"/> first. Join codes, serials and tokens are write-only: replies say
/// only whether one is set, and nothing secret is logged.
/// </summary>
public sealed class LmHubService
{
    public const string RLmBrowser = "LM browser";
    public const int NameMax = 40, DescriptionMax = 120;
    private static readonly string[] Sources = { "Cli", "Http", "File" };

    private readonly ServerJsonStore _store;
    private readonly CardServerConfig _live;
    private readonly LmHubProcess _proc;
    private readonly string _baseDir;
    private readonly ILogger<LmHubService> _log;
    private readonly string _browserAtStart;
    private readonly object _gate = new();
    private DateTime? _savedUtc;
    private DateTime? _appliedUtc;

    public LmHubService(ServerJsonStore store, IOptions<CardServerConfig> live, LmHubProcess proc, string baseDir, ILogger<LmHubService> log)
    {
        _store = store;
        _live = live.Value;
        _proc = proc;
        _baseDir = Path.GetFullPath(baseDir);
        _log = log;
        _browserAtStart = BrowserKey(TryFile()?.LmBrowser ?? _live.LmBrowser);
    }

    private CardServerConfig? TryFile()
    {
        try { return _store.ReadConfig(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>Settings as saved (server.json), so a change to LmsFile or the hub options is used right away.</summary>
    public LmHubConfigurations HubConfig => TryFile()?.LmHub ?? _live.LmHub;
    public LmBrowserConfigurations BrowserConfig => TryFile()?.LmBrowser ?? _live.LmBrowser;

    private static string BrowserKey(LmBrowserConfigurations b) => JsonSerializer.Serialize(new
    {
        b.Enabled, b.Source, b.RelayProgram, b.HubAddress, b.TokenFile, b.ListRelayId, b.HttpUrl, b.FilePath, b.RefreshSeconds,
        b.PickFreshSeconds, b.TimeoutSeconds, b.AllowPrivate, b.SeatControlTokenFile, b.SeatStatusSeconds,
        sb = new { b.ServerBrowser.Enabled, b.ServerBrowser.IncludeConfiguredMatchmaker, b.ServerBrowser.ProbeSeconds, b.ServerBrowser.ProbeTimeoutMs, b.ServerBrowser.PlayerProbesPerMinute },
    });

    private LmCatalogFile? Catalog(LmHubConfigurations h) =>
        string.IsNullOrWhiteSpace(h.LmsFile) ? null : new LmCatalogFile(LmHubProcess.Abs(_baseDir, h.LmsFile.Trim()), h.KeepBackups);

    // ---------- view ----------

    public LmCatalogView View(bool isLoopback)
    {
        var h = HubConfig;
        var b = BrowserConfig;
        var v = new LmCatalogView { Settings = SettingsView(h, b, isLoopback), Hub = HubStatus(h) };
        if (BrowserKey(b) != _browserAtStart) v.RestartNeeded.Add(RLmBrowser);
        var file = Catalog(h);
        if (file is null) return v;
        v.Configured = true;
        v.FileExists = file.Exists;
        if (!file.Exists) return v;
        try
        {
            var doc = file.Read();
            v.DefaultId = doc.EffectiveDefault ?? "";
            v.Lms = doc.Lms.Select(l => Entry(file, doc, l)).ToList();
            v.Error = file.Problem(doc);
        }
        catch (InvalidDataException ex) { v.Error = ex.Message; }
        return v;
    }

    private static LmCatalogEntryView Entry(LmCatalogFile f, LmCatalogDoc doc, LmEntry l) => new()
    {
        Id = l.Id, Name = string.IsNullOrWhiteSpace(l.Name) ? l.Id : l.Name!, Description = l.Description ?? "",
        Visibility = l.Public ? "public" : "private", Enabled = l.Enabled, IsDefault = l.Enabled && doc.EffectiveDefault == l.Id,
        JoinCodeSet = f.HasJoinCode(l),
        JoinCodeSource = !string.IsNullOrEmpty(l.JoinCode) ? "inline" : !string.IsNullOrEmpty(l.JoinCodeFile) ? "file" : "",
        MaxCabs = l.MaxCabs ?? LmCatalogFile.MaxSeats, Group = l.Group,
        Sharing = LmCatalogFile.NormSharing(l.Sharing) ?? l.Sharing ?? "", SeatConflict = LmCatalogFile.NormSeatConflict(l.SeatConflict) ?? l.SeatConflict ?? "",
        SerialSet = f.HasSerial(l),
    };

    private LmHubStatusView HubStatus(LmHubConfigurations h)
    {
        var managed = h.Managed;
        DateTime? saved, applied;
        lock (_gate) { saved = _savedUtc; applied = _appliedUtc; }
        var started = _proc.StartedAtUtc;
        return new LmHubStatusView
        {
            Mode = managed ? "managed" : "standalone",
            Running = _proc.Running, Pid = _proc.Pid, StartedAtUtc = _proc.Running ? started : null, Restarts = _proc.Restarts,
            LastExitCode = _proc.LastExitCode, LastError = managed ? _proc.LastError : null,
            RecentLog = managed ? _proc.RecentLog.ToList() : new(),
            RestartCommandSet = h.RestartCommand is { Count: > 0 } c && !string.IsNullOrWhiteSpace(c[0]),
            PendingApply = saved is { } s && (managed ? _proc.Running && (started is null || s > started) : applied is null || s > applied),
        };
    }

    private LmSettingsView SettingsView(LmHubConfigurations h, LmBrowserConfigurations b, bool isLoopback) => new()
    {
        Enabled = b.Enabled, Source = b.Source ?? "Cli", RelayProgram = b.RelayProgram ?? "", HubAddress = b.HubAddress ?? "",
        TokenFile = b.TokenFile ?? "", TokenFileExists = FileExists(b.TokenFile), ListRelayId = b.ListRelayId ?? "",
        HttpUrl = b.HttpUrl ?? "", FilePath = b.FilePath ?? "", RefreshSeconds = b.RefreshSeconds, PickFreshSeconds = b.PickFreshSeconds,
        TimeoutSeconds = b.TimeoutSeconds, AllowPrivate = b.AllowPrivate, SeatControlTokenFile = b.SeatControlTokenFile ?? "",
        SeatControlTokenFileExists = FileExists(b.SeatControlTokenFile), SeatStatusSeconds = b.SeatStatusSeconds,
        ServerBrowserEnabled = b.ServerBrowser.Enabled, IncludeConfiguredMatchmaker = b.ServerBrowser.IncludeConfiguredMatchmaker,
        ProbeSeconds = b.ServerBrowser.ProbeSeconds, ProbeTimeoutMs = b.ServerBrowser.ProbeTimeoutMs, PlayerProbesPerMinute = b.ServerBrowser.PlayerProbesPerMinute,
        LmsFile = h.LmsFile ?? "", HubManaged = h.Managed, HubProgram = h.Program ?? "", HubListen = h.Listen ?? "",
        HubTokenFile = h.TokenFile ?? "", HubTokenFileExists = FileExists(string.IsNullOrWhiteSpace(h.TokenFile) ? b.TokenFile : h.TokenFile),
        HubRelaysFile = h.RelaysFile ?? "", HubControlTokenFile = h.ControlTokenFile ?? "", HubSeatHoldSeconds = h.SeatHoldSeconds,
        HubMaxRelays = h.MaxRelays, HubSeatStateFile = h.SeatStateFile ?? "", HubLogDir = h.LogDir ?? "",
        HubRestartOnSave = h.RestartOnSave, HubRestartDelaySeconds = h.RestartDelaySeconds, CanEditPrograms = isLoopback,
    };

    private bool FileExists(string? p)
    {
        if (string.IsNullOrWhiteSpace(p)) return false;
        try { return File.Exists(LmHubProcess.Abs(_baseDir, p.Trim())); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    // ---------- catalog edits ----------

    public LmCatalogSaveResponse Edit(LmCatalogEditRequest r, bool isLoopback)
    {
        var h = HubConfig;
        var file = Catalog(h);
        if (file is null) return Fail("NotConfigured", "Set the LM list file (LmHub.LmsFile) first.", isLoopback);
        LmCatalogDoc doc;
        try { doc = file.Exists ? file.Read() : new LmCatalogDoc(); }
        catch (InvalidDataException ex) { return Fail("Invalid", "The LM list can't be read, so nothing was changed: " + ex.Message, isLoopback); }

        var op = (r.Op ?? "").Trim().ToLowerInvariant();
        var id = (r.Id ?? "").Trim().ToLowerInvariant();
        var codes = new Dictionary<string, string>();
        var serials = new Dictionary<string, string>();
        var lm = doc.Find(id);
        string? problem;
        string done;
        switch (op)
        {
            case "add":
                if (!LmCatalogFile.ValidId(id)) return Fail("Invalid", "The LM id must be 1-32 of a-z 0-9 - _ (for example casual or friends-2).", isLoopback);
                if (lm is not null) return Fail("Invalid", "An LM with that id is already in the list.", isLoopback);
                lm = new LmEntry { Id = id, Enabled = r.Enabled ?? true };
                problem = Apply(lm, r, codes, serials, adding: true);
                if (problem is not null) return Fail("Invalid", problem, isLoopback);
                doc.Lms.Add(lm);
                if (r.MakeDefault || doc.Lms.Count == 1) doc.Default = id;
                done = $"LM '{id}' added.";
                break;
            case "update":
                if (lm is null) return Fail("NotFound", "That LM isn't in the list.", isLoopback);
                problem = Apply(lm, r, codes, serials, adding: false);
                if (problem is not null) return Fail("Invalid", problem, isLoopback);
                if (r.Enabled is { } en) lm.Enabled = en;
                if (r.MakeDefault) doc.Default = id;
                done = $"LM '{id}' saved.";
                break;
            case "remove":
                if (lm is null) return Fail("NotFound", "That LM isn't in the list.", isLoopback);
                if (doc.EffectiveDefault == id && doc.Enabled.Count() > 1) return Fail("Invalid", "That's the default LM: make another LM the default first.", isLoopback);
                doc.Lms.Remove(lm);
                if (doc.Default == id) doc.Default = null;
                done = $"LM '{id}' removed.";
                break;
            case "default":
                if (lm is null) return Fail("NotFound", "That LM isn't in the list.", isLoopback);
                lm.Enabled = true;
                doc.Default = id;
                done = $"'{id}' is now the default LM.";
                break;
            case "enable":
            case "disable":
                if (lm is null) return Fail("NotFound", "That LM isn't in the list.", isLoopback);
                if (op == "disable" && doc.EffectiveDefault == id && doc.Enabled.Count() > 1) return Fail("Invalid", "That's the default LM: make another LM the default first.", isLoopback);
                lm.Enabled = op == "enable";
                done = op == "enable" ? $"LM '{id}' switched on." : $"LM '{id}' switched off (kept in {Path.GetFileName(file.DisabledPath)}).";
                break;
            default:
                return Fail("Invalid", "Unknown operation.", isLoopback);
        }

        var res = file.Write(doc, codes, serials);
        if (!res.Ok) return Fail("Invalid", res.Error!, isLoopback);
        lock (_gate) _savedUtc = DateTime.UtcNow;
        _log.LogInformation("LM catalog {Op} {Id} saved to {File}; backup {Backup}", op, id, file.Path, res.BackupName ?? "(new file)");

        var msgs = new List<string> { done };
        if (codes.Count > 0) msgs.Add("Join code saved. It is never shown again.");
        var apply = r.Apply ?? (h.Managed && h.RestartOnSave);
        if (apply) msgs.Add(ApplyToHub(h));
        else msgs.Add(h.Managed ? "Restart the hub to use the new list (connected relays reconnect)." : "Restart the hub service to use the new list (for example: systemctl restart exvs2-hub-seat).");
        return new LmCatalogSaveResponse { Success = true, Status = "Ok", Messages = msgs, Backup = res.BackupName, View = View(isLoopback) };
    }

    /// <summary>Copy request fields onto the entry (null = keep). Collects new secrets instead of storing them inline.</summary>
    private static string? Apply(LmEntry lm, LmCatalogEditRequest r, Dictionary<string, string> codes, Dictionary<string, string> serials, bool adding)
    {
        if (r.Name is not null)
        {
            var n = r.Name.Trim();
            if (n.Length > NameMax) return $"The LM name can be at most {NameMax} characters.";
            if (n.Any(char.IsControl) || n.IndexOfAny(new[] { '<', '>' }) >= 0) return "The LM name can't contain < > or control characters.";
            lm.Name = n.Length == 0 ? null : n;
        }
        if (r.Description is not null)
        {
            var d = r.Description.Trim();
            if (d.Length > DescriptionMax) return $"The description can be at most {DescriptionMax} characters.";
            if (d.Any(char.IsControl) || d.IndexOfAny(new[] { '<', '>' }) >= 0) return "The description can't contain < > or control characters.";
            lm.Description = d.Length == 0 ? null : d;
        }
        if (r.Visibility is not null)
        {
            var vis = r.Visibility.Trim().ToLowerInvariant();
            if (vis is not ("public" or "private")) return "Visibility must be public or private.";
            lm.Public = vis == "public";
            if (lm.Public) { lm.JoinCode = null; lm.JoinCodeFile = null; } // a public LM has no code
        }
        if (!string.IsNullOrEmpty(r.JoinCode))
        {
            var c = r.JoinCode.Trim();
            if (c.Length is < 4 or > 64 || c.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch)))
                return "The join code must be 4-64 characters with no spaces.";
            if (lm.Public) return "Only a private LM has a join code (set visibility to private).";
            codes[lm.Id] = c;
        }
        if (r.MaxCabs is { } m)
        {
            if (m is < 1 or > LmCatalogFile.MaxSeats) return $"Max cabs must be 1-{LmCatalogFile.MaxSeats}.";
            lm.MaxCabs = m == LmCatalogFile.MaxSeats ? null : m;
        }
        if (r.ClearGroup) lm.Group = null;
        else if (r.Group is { } g)
        {
            if (g > 255) return "The discovery group must be 0-255.";
            lm.Group = g;
        }
        if (r.Sharing is not null)
        {
            var s = LmCatalogFile.NormSharing(r.Sharing);
            if (s is null) return "Sharing must be isolated or shared-experimental.";
            lm.Sharing = s == "isolated" ? null : s;
        }
        if (r.SeatConflict is not null)
        {
            var s = LmCatalogFile.NormSeatConflict(r.SeatConflict);
            if (s is null) return "Seat conflict must be keep or replace.";
            lm.SeatConflict = s == "keep" ? null : s;
        }
        if (r.ClearSerial) lm.SerialFile = null;
        else if (!string.IsNullOrEmpty(r.Serial))
        {
            var s = r.Serial.Trim();
            if (s.Length is < 1 or > 64 || s.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch))) return "The LM serial must be 1-64 characters with no spaces.";
            serials[lm.Id] = s;
        }
        if (adding && !lm.Public && !codes.ContainsKey(lm.Id)) return "A private LM needs a join code.";
        return null;
    }

    // ---------- the hub ----------

    public LmCatalogSaveResponse HubAction(LmHubActionRequest r, bool isLoopback)
    {
        var h = HubConfig;
        var action = (r.Action ?? "").Trim().ToLowerInvariant();
        string msg;
        switch (action)
        {
            case "apply":
                msg = ApplyToHub(h);
                break;
            case "start" or "stop" or "restart" when !h.Managed:
                return Fail("Invalid", "The hub isn't managed by this server (LmHub.Managed is off). Use Apply, or restart its own service.", isLoopback);
            case "start":
                msg = _proc.Start() is { } e1 ? e1 : "Hub started.";
                break;
            case "stop":
                _proc.Stop();
                msg = "Hub stopped. Relays can't reach any LM until it starts again.";
                break;
            case "restart":
                if (_proc.Restart() is { } e2) { msg = e2; break; }
                lock (_gate) _appliedUtc = DateTime.UtcNow;
                msg = "Hub restarted with the current LM list.";
                break;
            default:
                return Fail("Invalid", "Unknown action.", isLoopback);
        }
        return new LmCatalogSaveResponse { Success = true, Status = "Ok", Messages = { msg }, View = View(isLoopback) };
    }

    /// <summary>Managed: restart the hub. Standalone: run RestartCommand (no shell, 30 s), or say what to do.</summary>
    private string ApplyToHub(LmHubConfigurations h)
    {
        if (h.Managed)
        {
            var e = _proc.Restart();
            if (e is not null) return "Saved, but the hub didn't start: " + e;
            lock (_gate) _appliedUtc = DateTime.UtcNow;
            return "Hub restarted with the new list (connected relays reconnect in a few seconds).";
        }
        if (h.RestartCommand is not { Count: > 0 } cmd || string.IsNullOrWhiteSpace(cmd[0]))
            return "No restart command is set (LmHub.RestartCommand in server.json): restart the hub service yourself to use the new list.";
        var (ok, text) = RunCommand(cmd);
        if (ok) lock (_gate) _appliedUtc = DateTime.UtcNow;
        _log.LogInformation("LM hub restart command finished: {Ok}", ok);
        return ok ? "Hub restart command ran." : "The hub restart command failed: " + text;
    }

    private (bool ok, string text) RunCommand(IReadOnlyList<string> cmd)
    {
        var psi = new ProcessStartInfo(cmd[0]) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = _baseDir };
        foreach (var a in cmd.Skip(1)) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEndAsync();
            var outp = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(30_000)) { try { p.Kill(true); } catch (InvalidOperationException) { } return (false, "timed out after 30 s"); }
            var last = (err.Result + "\n" + outp.Result).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
            last = LmHubProcess.MaskTokens(last);
            if (last.Length > 200) last = last[..200];
            return p.ExitCode == 0 ? (true, last) : (false, $"exit code {p.ExitCode}{(last.Length > 0 ? ": " + last : "")}");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return (false, ex.Message);
        }
    }

    // ---------- server.json settings ----------

    public LmCatalogSaveResponse SaveSettings(LmSettingsRequest r, bool isLoopback)
    {
        var problem = Validate(r, isLoopback);
        if (problem is not null) return Fail("Invalid", problem, isLoopback);
        var before = HubConfig;

        var res = _store.Update(s =>
        {
            var lb = ServerJsonStore.Obj(s, "LmBrowser");
            Set(lb, "Enabled", r.Enabled);
            if (r.Source is not null) lb["Source"] = Sources.First(x => x.Equals(r.Source.Trim(), StringComparison.OrdinalIgnoreCase));
            SetStr(lb, "RelayProgram", r.RelayProgram);
            SetStr(lb, "HubAddress", r.HubAddress);
            SetStr(lb, "TokenFile", r.TokenFile);
            SetStr(lb, "ListRelayId", r.ListRelayId);
            SetStr(lb, "HttpUrl", r.HttpUrl);
            SetStr(lb, "FilePath", r.FilePath);
            Set(lb, "RefreshSeconds", r.RefreshSeconds);
            Set(lb, "PickFreshSeconds", r.PickFreshSeconds);
            Set(lb, "TimeoutSeconds", r.TimeoutSeconds);
            Set(lb, "AllowPrivate", r.AllowPrivate);
            SetStr(lb, "SeatControlTokenFile", r.SeatControlTokenFile);
            Set(lb, "SeatStatusSeconds", r.SeatStatusSeconds);
            var sb = ServerJsonStore.Obj(lb, "ServerBrowser");
            Set(sb, "Enabled", r.ServerBrowserEnabled);
            Set(sb, "IncludeConfiguredMatchmaker", r.IncludeConfiguredMatchmaker);
            Set(sb, "ProbeSeconds", r.ProbeSeconds);
            Set(sb, "ProbeTimeoutMs", r.ProbeTimeoutMs);
            Set(sb, "PlayerProbesPerMinute", r.PlayerProbesPerMinute);
            var hub = ServerJsonStore.Obj(s, "LmHub");
            SetStr(hub, "LmsFile", r.LmsFile);
            Set(hub, "Managed", r.HubManaged);
            SetStr(hub, "Program", r.HubProgram);
            SetStr(hub, "Listen", r.HubListen);
            SetStr(hub, "TokenFile", r.HubTokenFile);
            SetStr(hub, "RelaysFile", r.HubRelaysFile);
            SetStr(hub, "ControlTokenFile", r.HubControlTokenFile);
            Set(hub, "SeatHoldSeconds", r.HubSeatHoldSeconds);
            Set(hub, "MaxRelays", r.HubMaxRelays);
            SetStr(hub, "SeatStateFile", r.HubSeatStateFile);
            SetStr(hub, "LogDir", r.HubLogDir);
            Set(hub, "RestartOnSave", r.HubRestartOnSave);
            Set(hub, "RestartDelaySeconds", r.HubRestartDelaySeconds);
        });
        if (!res.Ok) return Fail("WriteFailed", res.Error!, isLoopback);
        var after = res.Config!.LmHub;
        var msgs = new List<string> { "LM settings saved." };

        if (r.CreateLmsFile && Catalog(after) is { Exists: false } newFile)
        {
            var w = newFile.Write(new LmCatalogDoc { Default = "main", Lms = { new LmEntry { Id = "main", Name = "Main", Description = "default LM" } } });
            msgs.Add(w.Ok ? $"Created {newFile.Path} with one public LM \"main\"." : "Could not create the LM list: " + w.Error);
        }

        // The managed hub follows the saved settings now; the LM browser's hub connection after a restart.
        if (after.Managed && !before.Managed) msgs.Add(_proc.Start() is { } e ? "Hub not started: " + e : "Hub started.");
        else if (!after.Managed && before.Managed) { _proc.Stop(); msgs.Add("Managed hub stopped (start your hub service if you use one)."); }
        else if (after.Managed && HubArgsChanged(before, after)) msgs.Add("Restart the hub to use the new hub settings.");
        _log.LogInformation("LM settings saved; backup {Backup}", res.BackupName);
        var view = View(isLoopback);
        if (view.RestartNeeded.Count > 0) msgs.Add("Restart the server to use the new LM browser settings.");
        return new LmCatalogSaveResponse { Success = true, Status = "Ok", Messages = msgs, Backup = res.BackupName, View = view };
    }

    private static bool HubArgsChanged(LmHubConfigurations a, LmHubConfigurations b) =>
        JsonSerializer.Serialize(new { a.LmsFile, a.Program, a.Listen, a.TokenFile, a.RelaysFile, a.ControlTokenFile, a.SeatHoldSeconds, a.MaxRelays, a.SeatStateFile, a.LogDir })
        != JsonSerializer.Serialize(new { b.LmsFile, b.Program, b.Listen, b.TokenFile, b.RelaysFile, b.ControlTokenFile, b.SeatHoldSeconds, b.MaxRelays, b.SeatStateFile, b.LogDir });

    private string? Validate(LmSettingsRequest r, bool isLoopback)
    {
        if (!isLoopback && (r.RelayProgram is not null || r.HubProgram is not null))
            return "Program paths can only be changed on the PC running the server (http://localhost).";
        if (r.Source is not null && !Sources.Any(x => x.Equals(r.Source.Trim(), StringComparison.OrdinalIgnoreCase))) return "Source must be Cli, Http or File.";
        foreach (var (label, p) in new[] { ("LM browser program", r.RelayProgram), ("Hub program", r.HubProgram) })
            if (!string.IsNullOrWhiteSpace(p) && !FileExists(p)) return $"{label}: that file doesn't exist on the PC running the server.";
        foreach (var (label, p) in new[]
                 {
                     ("Token file", r.TokenFile), ("File path", r.FilePath), ("Seat control token file", r.SeatControlTokenFile), ("LM list file", r.LmsFile),
                     ("Hub token file", r.HubTokenFile), ("Relays file", r.HubRelaysFile), ("Hub control token file", r.HubControlTokenFile),
                     ("Seat state file", r.HubSeatStateFile), ("Log folder", r.HubLogDir), ("Program", r.RelayProgram), ("Hub program", r.HubProgram),
                 })
            if (PathProblem(p) is { } pp) return $"{label}: {pp}";
        if (!string.IsNullOrWhiteSpace(r.HubAddress) && !HostPort(r.HubAddress.Trim())) return "Hub address must be HOST:PORT (for example 203.0.113.5:48100).";
        if (!string.IsNullOrWhiteSpace(r.HttpUrl) && !(Uri.TryCreate(r.HttpUrl.Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https"))
            return "The hub list URL must start with http:// or https://.";
        if (r.ListRelayId is { } rid && (rid.Trim().Length is 0 or > 32 || rid.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '_' or '.'))))
            return "The list relay name must be 1-32 letters, digits, - _ or .";
        if (r.RefreshSeconds is < 3 or > 300) return "Refresh must be 3-300 seconds.";
        if (r.PickFreshSeconds is < 0 or > 60) return "Pick freshness must be 0-60 seconds.";
        if (r.TimeoutSeconds is < 2 or > 60) return "Timeout must be 2-60 seconds.";
        if (r.SeatStatusSeconds is < 1 or > 300) return "Seat status must be 1-300 seconds.";
        if (r.ProbeSeconds is < 5 or > 600) return "Server probe interval must be 5-600 seconds.";
        if (r.ProbeTimeoutMs is < 500 or > 30000) return "Server probe timeout must be 500-30000 ms.";
        if (r.PlayerProbesPerMinute is < 0 or > 120) return "Player probes per minute must be 0-120.";
        if (r.HubListen is { } l && !IPEndPoint.TryParse(l.Trim(), out _)) return "Hub listen must be IP:PORT, for example 0.0.0.0:48100.";
        if (r.HubSeatHoldSeconds is < 0 or > 3600) return "Seat hold must be 0-3600 seconds.";
        if (r.HubMaxRelays is < 1 or > 4096) return "Max relays must be 1-4096.";
        if (r.HubRestartDelaySeconds is < 0 or > 300) return "Restart delay must be 0-300 seconds.";
        if (r.LmsFile is { } lf && lf.Trim().Length > 0 && !lf.Trim().EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return "The LM list file must be a .json file.";
        if (r.HubManaged == true)
        {
            var lms = r.LmsFile ?? HubConfig.LmsFile;
            if (string.IsNullOrWhiteSpace(lms)) return "Set the LM list file before letting this server run the hub.";
        }
        return null;
    }

    private static string? PathProblem(string? p)
    {
        if (p is null || p.Trim().Length == 0) return null;
        var t = p.Trim();
        if (t.Length > 400 || t.Any(char.IsControl)) return "not a usable path.";
        try { _ = Path.GetFullPath(t); return null; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return "not a usable path."; }
    }

    private static bool HostPort(string s)
    {
        var i = s.LastIndexOf(':');
        if (i <= 0 || !int.TryParse(s[(i + 1)..], out var port) || port is < 1 or > 65535) return false;
        var host = s[..i].Trim('[', ']');
        return Uri.CheckHostName(host) != UriHostNameType.Unknown;
    }

    private static void Set<T>(JsonObject o, string key, T? v) where T : struct { if (v is { } x) o[key] = JsonValue.Create(x); }
    private static void SetStr(JsonObject o, string key, string? v) { if (v is not null) o[key] = v.Trim(); }

    private LmCatalogSaveResponse Fail(string status, string message, bool isLoopback) =>
        new() { Status = status, Messages = { message }, View = View(isLoopback) };
}
