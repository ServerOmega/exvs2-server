using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ServerInfinite.Models.Config;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Operator;

/// <summary>
/// [2026-12-17 all options] The All options page: view and change every card server / matchmaking / LM option in
/// server.json. Saves go through <see cref="ServerJsonStore"/> (validated the way the server binds it, backup of the old
/// file, temp file + move). Options the server reads live are applied at once; the rest say "applies after restart".
/// The saved file is cached in memory (re-read only when the file's time changes), so nothing here touches the disk on
/// a matchmaking path. Every change goes to the audit log with old → new (secrets masked).
/// </summary>
public sealed class ConfigOptionsService
{
    private readonly ServerJsonStore _store;
    private readonly CardServerConfig _live;
    private readonly OperatorAuditLog? _audit;
    private readonly CardServerConfig _defaults = new();
    private readonly object _gate = new();
    private CardServerConfig? _file;
    private DateTime _fileTime;

    public ConfigOptionsService(ServerJsonStore store, IOptions<CardServerConfig> live, OperatorAuditLog? audit = null)
    {
        _store = store;
        _live = live.Value;
        _audit = audit;
    }

    public static string? EditPermission(string group) => group switch
    {
        ConfigOptions.GroupMatchmaking => OperatorPermissions.ConfigMatchmaking,
        ConfigOptions.GroupLm => OperatorPermissions.ConfigLm,
        ConfigOptions.GroupCard => OperatorPermissions.ConfigCard,
        _ => null, // admin only
    };

    public static bool CanEdit(OperatorPrincipal p, ConfigOption o) =>
        !o.Locked && (p.IsAdmin || (EditPermission(o.Group) is { } perm && p.Can(perm)));

    public static bool CanView(OperatorPrincipal p) => p.Can(OperatorPermissions.ConfigView);

    private CardServerConfig File_()
    {
        lock (_gate)
        {
            var t = File.GetLastWriteTimeUtc(_store.Path);
            if (_file is null || t != _fileTime) { _file = _store.ReadConfig(); _fileTime = t; }
            return _file;
        }
    }

    public ConfigOptionsView View(OperatorPrincipal p)
    {
        var file = File_();
        var view = new ConfigOptionsView { Success = true };
        foreach (var g in ConfigOptions.All.GroupBy(o => o.Section))
        {
            var sec = new ConfigSectionView { Name = g.Key };
            foreach (var o in g)
            {
                var running = ConfigOptions.Get(_live, o);
                var saved = ConfigOptions.Get(file, o);
                var def = ConfigOptions.Get(_defaults, o);
                var row = new ConfigOptionView
                {
                    Path = o.Path, Name = o.Name, Kind = o.Kind, Description = o.Description, Group = o.Group,
                    Secret = o.Secret, Locked = o.Locked, LockReason = o.LockReason, Live = o.Live,
                    Choices = o.Choices?.ToList(), Min = o.Min, Max = o.Max, CanEdit = CanEdit(p, o),
                };
                if (o.Secret)
                {
                    row.Value = string.IsNullOrEmpty(saved as string) ? "" : "(set)";
                    row.IsSet = !string.IsNullOrEmpty(saved as string);
                    row.IsDefault = string.IsNullOrEmpty(saved as string);
                    row.Default = "";
                    row.PendingRestart = !o.Live && !Equals(running as string ?? "", saved as string ?? "");
                }
                else
                {
                    row.Value = ConfigOptions.Show(saved);
                    row.Running = ConfigOptions.Show(running);
                    row.Default = ConfigOptions.Show(def);
                    row.IsDefault = row.Value == row.Default;
                    row.PendingRestart = !o.Live && row.Value != row.Running;
                }
                sec.Options.Add(row);
            }
            view.Sections.Add(sec);
        }
        view.RestartPending = view.Sections.SelectMany(s => s.Options).Count(o => o.PendingRestart);
        return view;
    }

    public ConfigSaveResponse Save(OperatorPrincipal p, ConfigSaveRequest r)
    {
        var res = new ConfigSaveResponse();
        if (r.Changes.Count == 0) { res.Messages.Add("Nothing to save."); return res; }
        if (r.Changes.Count > 200) { res.Messages.Add("Too many changes at once."); return res; }
        var plan = new List<(ConfigOption O, object? Value, System.Text.Json.Nodes.JsonNode? Json, string OldShown, string NewShown)>();
        var file = File_();
        foreach (var c in r.Changes)
        {
            var o = ConfigOptions.Find(c.Path ?? "");
            if (o is null) { res.Messages.Add($"{c.Path}: unknown option."); continue; }
            if (o.Locked) { res.Messages.Add($"{o.Path}: locked. {o.LockReason}"); continue; }
            if (!CanEdit(p, o)) { res.Messages.Add($"{o.Path}: your account can't change this. Ask an admin."); continue; }
            var text = c.Reset ? (o.Secret ? "" : ConfigOptions.Show(ConfigOptions.Get(_defaults, o))) : c.Value;
            if (!ConfigOptions.TryParse(o, text, out var value, out var json, out var err)) { res.Messages.Add($"{o.Path}: {err}"); continue; }
            var old = ConfigOptions.Get(file, o);
            plan.Add((o, value, json, Mask(o, old), Mask(o, value)));
        }
        if (res.Messages.Count > 0) return res; // all or nothing
        var w = _store.Update(s =>
        {
            foreach (var (o, _, json, _, _) in plan)
            {
                var parts = o.Path.Split('.');
                var node = s;
                for (var i = 0; i < parts.Length - 1; i++) node = ServerJsonStore.Obj(node, parts[i]);
                node[parts[^1]] = json?.DeepClone();
            }
        });
        if (!w.Ok) { res.Messages.Add(w.Error ?? "Couldn't save server.json."); return res; }
        lock (_gate) { _file = w.Config; _fileTime = File.GetLastWriteTimeUtc(_store.Path); }
        foreach (var (o, value, _, oldShown, newShown) in plan)
        {
            if (o.Live) { ConfigOptions.Set(_live, o, value); res.Applied.Add(o.Path); }
            else res.RestartNeeded.Add(o.Path);
            _audit?.Add(p.Username, "changed option", o.Path, $"{oldShown} -> {newShown}{(o.Live ? "" : " (after restart)")}");
        }
        res.Success = true;
        res.Backup = w.BackupName;
        res.Messages.Add(res.RestartNeeded.Count == 0 ? "Saved and applied." : $"Saved. {res.RestartNeeded.Count} option(s) apply after a restart.");
        return res;
    }

    private static string Mask(ConfigOption o, object? v) =>
        o.Secret ? (string.IsNullOrEmpty(v as string) ? "(empty)" : "(secret)") : $"\"{ConfigOptions.Show(v)}\"";
}

/// <summary>
/// [2026-12-17 all options] Restart button. Under systemd (the VPS unit has Restart=always) the server just stops and
/// systemd starts it again. Anywhere else it starts a new copy of itself that waits for this one to exit (so the ports
/// are free), then stops.
/// </summary>
public sealed class ServerRestart
{
    public const string WaitFlag = "--restart-wait-pid";
    private readonly IHostApplicationLifetime? _life;
    private int _started;

    public ServerRestart(IHostApplicationLifetime? life = null) => _life = life;

    public static bool UnderSystemd => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("INVOCATION_ID"));

    public string Restart()
    {
        if (_life is null) return "Restart isn't available here.";
        if (Interlocked.Exchange(ref _started, 1) == 1) return "A restart is already on its way.";
        if (!UnderSystemd)
        {
            try
            {
                var exe = Environment.ProcessPath;
                if (exe is null) { _started = 0; return "Couldn't find the server program to start again. Restart it yourself."; }
                var psi = new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Environment.CurrentDirectory };
                foreach (var a in Environment.GetCommandLineArgs().Skip(1).Where(a => a != WaitFlag)) psi.ArgumentList.Add(a);
                psi.ArgumentList.Add(WaitFlag);
                psi.ArgumentList.Add(Environment.ProcessId.ToString());
                psi.ArgumentList.Add(SetupBrowser.NoBrowserFlag);
                Process.Start(psi)?.Dispose();
            }
            catch (Exception ex) { _started = 0; return "Couldn't start the server again (" + ex.Message + "). Nothing was stopped."; }
        }
        _ = Task.Run(async () => { await Task.Delay(800); _life.StopApplication(); });
        return "Restarting. The page reconnects in about 10-30 seconds.";
    }

    /// <summary>Called first thing at start: a restarted copy waits (max 60 s) for the old one to exit.</summary>
    public static string[] WaitForOld(string[] args)
    {
        var i = Array.IndexOf(args, WaitFlag);
        if (i < 0) return args;
        if (i + 1 < args.Length && int.TryParse(args[i + 1], out var pid))
        {
            try { using var old = Process.GetProcessById(pid); old.WaitForExit(60_000); }
            catch (ArgumentException) { } // already gone
            catch (InvalidOperationException) { }
            return args.Take(i).Concat(args.Skip(i + 2)).ToArray();
        }
        return args.Take(i).Concat(args.Skip(i + 1)).ToArray();
    }
}
