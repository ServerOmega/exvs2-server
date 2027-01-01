using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using ServerInfinite.LmRelay;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.GameFolders;

/// <summary>
/// [exvs2-lobbies 2026-11-19] Operator "Game folders": the cab folders on this PC and the settings the launcher edits
/// in them. Only three files are ever written: config.ini, lmnfig.ini and 29\testmode_pcb.json (never exe / dll /
/// card.ini). Rules: only while that cab's game isn't running; a preview of exactly what changes, applied only with
/// the preview's fingerprint (so nothing changed in between); a timestamped backup of every file first; written to a
/// temp file and moved; read back and checked, and every file put back if a check fails; Undo restores the latest
/// save's backups (also only while closed). Serials, card codes and boot tokens are never read out or shown; the log
/// names files and keys, never values.
/// </summary>
public sealed class GameFoldersService
{
    public const int MaxFolders = 16;
    public static readonly string[] OpeningScreenSkipValues = { "None", "SkipReminder", "SkipBrand", "SkipAll" };
    private static readonly Regex ResolutionRx = new(@"^\d{3,4}p$", RegexOptions.CultureInvariant);
    private static readonly Regex HostRx = new(@"^(?=.{1,253}$)[A-Za-z0-9](?:[A-Za-z0-9\-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9\-]{0,61}[A-Za-z0-9])?)*$", RegexOptions.CultureInvariant);
    private static readonly string[] EditableFiles = { GameFolderCheck.ConfigIni, GameFolderCheck.LmIni, GameFolderCheck.PcbJson };

    private readonly ServerJsonStore _store;
    private readonly CardServerConfig _live;
    private readonly ICabProcessCheck _check;
    private readonly ILogger<GameFoldersService> _log;
    private readonly Func<IEnumerable<string>?> _listen;
    private readonly Func<DateTime> _now;
    private readonly object _write = new();

    /// <summary>Tests only: runs after each file is written in Apply (to simulate a disk that doesn't keep the write).</summary>
    internal Action<string>? AfterWriteForTests { get; set; }

    public GameFoldersService(ServerJsonStore store, IOptions<CardServerConfig> live, ICabProcessCheck check, ILogger<GameFoldersService> log,
        Func<IEnumerable<string>?>? listenAddresses = null, Func<DateTime>? now = null)
    {
        _store = store;
        _live = live.Value;
        _check = check;
        _log = log;
        _listen = listenAddresses ?? (() => null);
        _now = now ?? (() => DateTime.Now);
    }

    /// <summary>Folder browsing stays off on a public matchmaker or an Open host.</summary>
    private bool BrowseAllowed()
    {
        if (!_live.GameFolders.AllowBrowse) return false;
        var mode = ServerInfinite.Lobbies.NetworkAccess.ParseMode(_live.Security.AccessMode);
        return mode == ServerInfinite.Lobbies.AccessMode.LanOnly;
    }

    // ---------- folders ----------

    public GameFolderListResponse List()
    {
        var options = CardServers();
        return new GameFolderListResponse
        {
            Success = true, Status = "Ok", AllowBrowse = BrowseAllowed(), CardServers = options,
            Cabs = _live.GameFolders.Folders.Select(f => View(f, options)).ToList(),
        };
    }

    public GameFolderListResponse EditFolders(GameFolderEditRequest r)
    {
        var op = (r.Op ?? "").Trim().ToLowerInvariant();
        var name = (r.Name ?? "").Trim();
        var list = _live.GameFolders.Folders;
        var existing = list.FindIndex(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
        string? problem = null;
        string? path = null;
        switch (op)
        {
            case "add":
                problem = NameProblem(name) ?? (existing >= 0 ? "A cab with that name is already in the list." : null)
                          ?? (list.Count >= MaxFolders ? $"Up to {MaxFolders} game folders." : null);
                if (problem is null)
                {
                    var c = GameFolderCheck.Check(r.Path);
                    if (!c.Ok) problem = string.Join(" ", c.Issues);
                    else if (list.Any(f => SamePath(f.Path, c.Path!))) problem = "That folder is already in the list.";
                    path = c.Path;
                }
                break;
            case "rename":
                var nn = (r.NewName ?? "").Trim();
                problem = existing < 0 ? "That cab isn't in the list." : NameProblem(nn)
                          ?? (list.Any(f => !ReferenceEquals(f, list[existing]) && string.Equals(f.Name, nn, StringComparison.OrdinalIgnoreCase)) ? "A cab with that name is already in the list." : null);
                break;
            case "remove":
                problem = existing < 0 ? "That cab isn't in the list." : null;
                break;
            default:
                problem = "Unknown operation.";
                break;
        }
        if (problem is not null) return Fail(problem);

        var next = list.Select(f => new GameFolderEntryConfig { Name = f.Name, Path = f.Path }).ToList();
        if (op == "add") next.Add(new GameFolderEntryConfig { Name = name, Path = path! });
        else if (op == "rename") next[existing].Name = r.NewName!.Trim();
        else next.RemoveAt(existing);

        var res = _store.Update(s =>
        {
            var gf = ServerJsonStore.Obj(s, "GameFolders");
            var arr = new JsonArray();
            foreach (var f in next) arr.Add(new JsonObject { ["Name"] = f.Name, ["Path"] = f.Path });
            gf["Folders"] = arr;
            if (gf["AllowBrowse"] is null) gf["AllowBrowse"] = _live.GameFolders.AllowBrowse;
        });
        if (!res.Ok) return Fail(res.Error!);
        _live.GameFolders.Folders = next;
        _log.LogInformation("Game folders: {Op} {Name} (now {Count})", op, op == "rename" ? r.NewName!.Trim() : name, next.Count);
        // Removing a folder only forgets it; no file in it is touched.
        var l = List();
        l.Messages.Add(op switch { "add" => "Added.", "rename" => "Renamed.", _ => "Removed from the list. Nothing in the folder was changed." });
        return l;
    }

    private static string? NameProblem(string n) =>
        n.Length == 0 ? "Give the cab a name, for example Main or P2."
        : n.Length > 30 ? "Up to 30 characters."
        : n.Any(c => char.IsControl(c) || c is '<' or '>') ? "The name can't contain < > or control characters." : null;

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static GameFolderListResponse Fail(string m) => new() { Status = "Invalid", Messages = { m } };

    // ---------- card server choices ----------

    public List<CardServerOption> CardServers()
    {
        var list = new List<CardServerOption> { new() { Id = "this", Label = "This server (same PC)", Value = "127.0.0.1:" + ThisPort() } };
        var file = _store.ReadConfig();
        var mm = (file.OnlineMatching.MatchUrl ?? "").Trim();
        if (mm.Length > 0 && HostPort(mm) is { } m) list.Add(new() { Id = "matchmaker", Label = "The matchmaker's card server", Value = m });
        foreach (var s in file.LmBrowser.ServerBrowser.Servers ?? new())
            if (!string.IsNullOrWhiteSpace(s.Name) && HostPort(s.Url) is { } hp && list.All(o => o.Id != "list:" + s.Name.Trim()))
                list.Add(new() { Id = "list:" + s.Name.Trim(), Label = s.Name.Trim(), Value = hp });
        return list;
    }

    private int ThisPort()
    {
        var url = SetupUrl.Url(_listen());
        return Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Port : 28080;
    }

    /// <summary>http://host:port/match → host:port (the matchmaker's card server answers on the same port).</summary>
    public static string? HostPort(string? url)
    {
        var uri = ServerBrowserService.StatusUri(url);
        if (uri is null) return null;
        var host = uri.HostNameType == UriHostNameType.IPv6 ? "[" + uri.Host.Trim('[', ']') + "]" : uri.Host;
        return host + ":" + uri.Port;
    }

    /// <summary>A typed card server: host or IPv4 with an optional :port (default 28080). No scheme or path needed.</summary>
    public static string? NormalizeCardServer(string? raw, out string? problem)
    {
        problem = null;
        var t = (raw ?? "").Trim();
        if (t.Contains("://", StringComparison.Ordinal)) t = t[(t.IndexOf("://", StringComparison.Ordinal) + 3)..];
        var slash = t.IndexOf('/');
        if (slash >= 0) t = t[..slash];
        if (t.Length == 0) { problem = "Enter the card server address, for example 192.168.1.10:28080."; return null; }
        var host = t;
        var port = 28080;
        var colon = t.LastIndexOf(':');
        if (colon > 0)
        {
            host = t[..colon];
            if (!int.TryParse(t[(colon + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
            { problem = "The port must be a number from 1 to 65535."; return null; }
        }
        if (IPAddress.TryParse(host, out var ip))
        {
            if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) { problem = "Use an IPv4 address or a host name."; return null; }
            host = ip.ToString();
        }
        else if (!HostRx.IsMatch(host)) { problem = "That isn't a host name or IPv4 address."; return null; }
        return host + ":" + port;
    }

    private static bool SameServer(string? a, string? b)
    {
        static string N(string? s)
        {
            var t = (s ?? "").Trim().ToLowerInvariant();
            return t.StartsWith("localhost:", StringComparison.Ordinal) ? "127.0.0.1" + t[9..] : t;
        }
        return N(a).Length > 0 && N(a) == N(b);
    }

    // ---------- reading a cab ----------

    private GameCabView View(GameFolderEntryConfig f, List<CardServerOption> options)
    {
        var v = new GameCabView { Name = f.Name, Path = f.Path };
        var c = GameFolderCheck.Check(f.Path);
        v.Valid = c.Ok; v.Issues = c.Issues; v.HasConfig = c.HasConfig; v.HasLmnfig = c.HasLmnfig; v.HasPcb = c.HasPcb;
        if (c.Path is null || !Directory.Exists(c.Path)) return v;
        v.Running = _check.Running(c.Path);
        var cfg = LoadIni(Path.Combine(c.Path, GameFolderCheck.ConfigIni));
        var lm = LoadIni(Path.Combine(c.Path, GameFolderCheck.LmIni));
        if (cfg is not null)
        {
            v.ClientServer = cfg.Get("config", "Server");
            v.ClientIp = cfg.Get("config", "IpAddress");
            v.Windowed = Bool(cfg.Get("config", "Windowed"));
            v.Borderless = Bool(cfg.Get("config", "BorderlessWindow"));
            v.OpeningScreenSkip = cfg.Get("config", "OpeningScreenSkip");
            v.Resolution = cfg.Get("display", "Resolution");
            v.FramerateLimit = Bool(cfg.Get("display", "FramerateLimit"));
            v.SerialSet = !string.IsNullOrWhiteSpace(cfg.Get("config", "serial"));
        }
        if (lm is not null)
        {
            v.LmServer = lm.Get("config", "Server");
            v.LmIp = lm.Get("config", "IpAddress");
            v.LmSocketHook = lm.Get("config", "DisableSocketHook");
        }
        var pcbPath = Path.Combine(c.Path, GameFolderCheck.PcbJson);
        if (File.Exists(pcbPath))
        {
            try
            {
                var st = TestModePcb.Read(File.ReadAllBytes(pcbPath));
                if (st.Ok)
                {
                    v.Terminal = st.Terminal;
                    v.BattleModes = st.BattleModes.Select(b => new GameBattleModeItem { Setting = TestModePcb.ShortKey(b.Key), Value = b.Value }).ToList();
                }
                else v.PcbError = st.Error;
            }
            catch (Exception) { v.PcbError = "testmode_pcb.json can't be read."; }
        }
        v.CardServerMatch = options.FirstOrDefault(o => SameServer(o.Value, v.ClientServer))?.Id;
        var latest = LatestStamp(c.Path);
        v.CanUndo = latest is not null;
        v.LastChange = latest is null ? null : GameFolderBackups.ParseStamp(latest);
        return v;
    }

    private static IniText? LoadIni(string path)
    {
        try { return File.Exists(path) ? IniText.Parse(File.ReadAllBytes(path)) : null; }
        catch (Exception) { return null; }
    }

    private static bool? Bool(string? v) =>
        v is null ? null : v.Trim().Equals("True", StringComparison.OrdinalIgnoreCase) ? true : v.Trim().Equals("False", StringComparison.OrdinalIgnoreCase) ? false : null;

    private static string BoolText(bool b) => b ? "True" : "False";

    // ---------- planning a change ----------

    private sealed class FilePlan
    {
        public required string Rel { get; init; }
        public required string FullPath { get; init; }
        public required byte[] Before { get; init; }
        public required byte[] After { get; init; }
        public required Func<byte[], string?> Verify { get; init; }
        public List<GameChangeLine> Lines { get; } = new();
        public List<string> Keys { get; } = new();
    }

    private sealed record Plan(string Root, List<FilePlan> Files, string Fingerprint, List<string> Problems);

    private Plan BuildPlan(string root, GameCabChangeRequest r)
    {
        var problems = new List<string>();
        var files = new List<FilePlan>();

        // Card server.
        string? server = null;
        switch ((r.CardServerMode ?? "keep").Trim().ToLowerInvariant())
        {
            case "keep": case "": break;
            case "this": server = CardServers().First(o => o.Id == "this").Value; break;
            case "matchmaker":
                server = CardServers().FirstOrDefault(o => o.Id == "matchmaker")?.Value;
                if (server is null) problems.Add("No matchmaker is set in Settings, so there's no matchmaker card server to use.");
                break;
            case "list":
                server = CardServers().FirstOrDefault(o => string.Equals(o.Id, "list:" + (r.CardServerList ?? "").Trim(), StringComparison.OrdinalIgnoreCase))?.Value;
                if (server is null) problems.Add("Pick a server from the list.");
                break;
            case "custom":
                server = NormalizeCardServer(r.CardServerCustom, out var sp);
                if (sp is not null) problems.Add(sp);
                break;
            default: problems.Add("Unknown card server choice."); break;
        }
        var clientIp = Ip(r.ClientIp, "config.ini IpAddress", problems);
        var lmIp = Ip(r.LmIp, "lmnfig.ini IpAddress", problems);
        if (r.Terminal is int t && t is < TestModePcb.MinTerminal or > TestModePcb.MaxTerminal) problems.Add("TERMINAL No. is 1 to 16.");
        var res = string.IsNullOrWhiteSpace(r.Resolution) ? null : r.Resolution.Trim();
        if (res is not null && !ResolutionRx.IsMatch(res)) problems.Add("Resolution looks like 1080p or 720p.");
        var skip = string.IsNullOrWhiteSpace(r.OpeningScreenSkip) ? null : OpeningScreenSkipValues.FirstOrDefault(x => x.Equals(r.OpeningScreenSkip.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(r.OpeningScreenSkip) && skip is null) problems.Add("Opening screen skip is None, SkipReminder, SkipBrand or SkipAll.");

        // config.ini
        var cfgSets = new List<(string Section, string Key, string Value, bool Address)>();
        if (server is not null) cfgSets.Add(("config", "Server", server, true));
        if (clientIp is not null) cfgSets.Add(("config", "IpAddress", clientIp, true));
        if (r.Windowed is bool w) cfgSets.Add(("config", "Windowed", BoolText(w), false));
        if (r.Borderless is bool b) cfgSets.Add(("config", "BorderlessWindow", BoolText(b), false));
        if (skip is not null) cfgSets.Add(("config", "OpeningScreenSkip", skip, false));
        if (res is not null) cfgSets.Add(("display", "Resolution", res, false));
        if (r.FramerateLimit is bool fl) cfgSets.Add(("display", "FramerateLimit", BoolText(fl), false));
        PlanIni(root, GameFolderCheck.ConfigIni, cfgSets, files, problems);

        // lmnfig.ini
        var lmSets = new List<(string Section, string Key, string Value, bool Address)>();
        if (server is not null && r.AlsoLm) lmSets.Add(("config", "Server", server, true));
        if (lmIp is not null) lmSets.Add(("config", "IpAddress", lmIp, true));
        if (r.LmSocketHookOn) lmSets.Add(("config", "DisableSocketHook", "False", false));
        var lmPath = Path.Combine(root, GameFolderCheck.LmIni);
        if (lmSets.Count > 0 && !File.Exists(lmPath) && server is not null && r.AlsoLm && lmIp is null && !r.LmSocketHookOn)
            lmSets.Clear(); // this cab folder has no LM: Server= goes to config.ini only
        PlanIni(root, GameFolderCheck.LmIni, lmSets, files, problems);

        // 29\testmode_pcb.json
        var pcbChanges = new Dictionary<string, long>(StringComparer.Ordinal);
        var pcbPath = Path.Combine(root, GameFolderCheck.PcbJson);
        if (r.Terminal is not null || r.BattleModeOnline)
        {
            if (!File.Exists(pcbPath)) problems.Add("29\\testmode_pcb.json isn't in this folder; TERMINAL No. and battle mode are set in the cab's test menu then.");
            else
            {
                var before = File.ReadAllBytes(pcbPath);
                var st = TestModePcb.Read(before);
                if (!st.Ok) problems.Add("testmode_pcb.json: " + st.Error + ".");
                else
                {
                    var lines = new List<GameChangeLine>();
                    if (r.Terminal is int term and >= TestModePcb.MinTerminal and <= TestModePcb.MaxTerminal)
                    {
                        if (st.Terminal is null) problems.Add("testmode_pcb.json has no TERMINAL No. (networkId).");
                        else if (st.Terminal != term)
                        {
                            pcbChanges[TestModePcb.TerminalKey] = term;
                            lines.Add(new GameChangeLine { File = "29\\testmode_pcb.json", Setting = "TERMINAL No. (networkId)", Before = st.Terminal.ToString(), After = term.ToString() });
                        }
                    }
                    if (r.BattleModeOnline)
                    {
                        if (st.BattleModes.Count == 0) problems.Add("testmode_pcb.json has no battleMode settings.");
                        foreach (var (k, v) in st.BattleModes.Where(x => x.Value != TestModePcb.OnlineBattleMode))
                        {
                            pcbChanges[k] = TestModePcb.OnlineBattleMode;
                            lines.Add(new GameChangeLine { File = "29\\testmode_pcb.json", Setting = "battleMode " + TestModePcb.ShortKey(k), Before = v.ToString(), After = "0 (online)" });
                        }
                    }
                    if (pcbChanges.Count > 0)
                    {
                        var after = TestModePcb.Patch(st, pcbChanges, out var perr);
                        if (after is null) problems.Add("testmode_pcb.json: " + perr);
                        else
                        {
                            var changes = new Dictionary<string, long>(pcbChanges, StringComparer.Ordinal);
                            var fp = new FilePlan
                            {
                                Rel = GameFolderCheck.PcbJson, FullPath = pcbPath, Before = before, After = after,
                                Verify = written => TestModePcb.VerifyOnlyChanged(before, written, changes),
                            };
                            fp.Lines.AddRange(lines);
                            fp.Keys.AddRange(changes.Keys.Select(k => k == TestModePcb.TerminalKey ? "TERMINAL No." : "battleMode"));
                            files.Add(fp);
                        }
                    }
                }
            }
        }
        return new Plan(root, files, Fingerprint(root), problems);
    }

    private static string? Ip(string? raw, string label, List<string> problems)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var t = raw.Trim();
        if (IPAddress.TryParse(t, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && t.Count(ch => ch == '.') == 3)
            return ip.ToString();
        problems.Add(label + " must be an IPv4 address like 192.168.1.20.");
        return null;
    }

    private static void PlanIni(string root, string rel, List<(string Section, string Key, string Value, bool Address)> sets, List<FilePlan> files, List<string> problems)
    {
        if (sets.Count == 0) return;
        var path = Path.Combine(root, rel);
        if (!File.Exists(path)) { problems.Add(rel + " isn't in this folder, so " + string.Join(", ", sets.Select(s => s.Key)) + " can't be set."); return; }
        var before = File.ReadAllBytes(path);
        var doc = IniText.Parse(before);
        var next = doc.Clone();
        var plan = new List<GameChangeLine>();
        var keys = new List<string>();
        foreach (var (section, key, value, address) in sets)
        {
            var old = next.Get(section, key);
            if (next.Set(section, key, value))
            {
                plan.Add(new GameChangeLine { File = rel, Setting = $"[{section}] {key}", Before = old, After = value, Address = address });
                keys.Add(key);
            }
        }
        if (plan.Count == 0) return;
        var after = next.ToBytes();
        var expected = sets.ToList();
        var fp = new FilePlan
        {
            Rel = rel, FullPath = path, Before = before, After = after,
            Verify = written =>
            {
                var d = IniText.Parse(written);
                foreach (var (s, k, v, _) in expected)
                    if (d.Get(s, k) != v) return $"{rel} [{s}] {k} didn't read back";
                return null;
            },
        };
        fp.Lines.AddRange(plan);
        fp.Keys.AddRange(keys);
        files.Add(fp);
    }

    /// <summary>SHA-256 over the three editable files as they are now (missing = "-").</summary>
    public static string Fingerprint(string root)
    {
        using var sha = SHA256.Create();
        var sb = new StringBuilder();
        foreach (var rel in EditableFiles)
        {
            var p = Path.Combine(root, rel);
            sb.Append(rel).Append('=');
            try { sb.Append(File.Exists(p) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))) : "-"); }
            catch (Exception) { sb.Append('?'); }
            sb.Append(';');
        }
        return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString())))[..32].ToLowerInvariant();
    }

    private (GameFolderEntryConfig? entry, string? root, GameCabChangeResponse? error) Find(string? name)
    {
        var f = _live.GameFolders.Folders.FirstOrDefault(x => string.Equals(x.Name, (name ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
        if (f is null) return (null, null, new GameCabChangeResponse { Status = "NotFound", Messages = { "That cab isn't in the list." } });
        var c = GameFolderCheck.Check(f.Path);
        if (!c.Ok) return (f, null, new GameCabChangeResponse { Status = "Invalid", Messages = c.Issues });
        return (f, c.Path, null);
    }

    // ---------- preview / apply / undo ----------

    public GameCabChangeResponse Preview(GameCabChangeRequest r)
    {
        var (f, root, err) = Find(r.Name);
        if (err is not null) return err;
        var plan = BuildPlan(root!, r);
        var running = _check.Running(root!);
        var resp = new GameCabChangeResponse
        {
            Success = plan.Problems.Count == 0, Status = plan.Problems.Count > 0 ? "Invalid" : plan.Files.Count == 0 ? "Unchanged" : "Preview",
            Fingerprint = plan.Fingerprint, Running = running, Changes = plan.Files.SelectMany(x => x.Lines).ToList(),
            Cab = View(f!, CardServers()),
        };
        resp.Messages.AddRange(plan.Problems);
        if (plan.Problems.Count == 0 && plan.Files.Count == 0) resp.Messages.Add("Nothing would change: the files already have these values.");
        if (running is not null) resp.Messages.Add("Close this cab first: " + running + ". Nothing is saved while it runs.");
        return resp;
    }

    public GameCabChangeResponse Apply(GameCabChangeRequest r)
    {
        var (f, root, err) = Find(r.Name);
        if (err is not null) return err;
        lock (_write)
        {
            var running = _check.Running(root!);
            if (running is not null)
                return new GameCabChangeResponse { Status = "Running", Running = running, Messages = { "Close this cab first: " + running + ". Nothing was changed." }, Cab = View(f!, CardServers()) };
            var plan = BuildPlan(root!, r);
            if (plan.Problems.Count > 0) return new GameCabChangeResponse { Status = "Invalid", Messages = plan.Problems };
            if (string.IsNullOrEmpty(r.Fingerprint) || !string.Equals(r.Fingerprint, plan.Fingerprint, StringComparison.Ordinal))
            {
                var p = Preview(r);
                p.Success = false;
                p.Status = "Stale";
                p.Messages.Insert(0, "The files changed since the preview (or there was no preview). Check the new preview and confirm again.");
                return p;
            }
            if (plan.Files.Count == 0) return new GameCabChangeResponse { Success = true, Status = "Unchanged", Messages = { "Nothing to change." }, Cab = View(f!, CardServers()) };
            foreach (var fp in plan.Files)
                if (WriteProblem(root!, fp.FullPath) is { } wp) return new GameCabChangeResponse { Status = "WriteFailed", Messages = { wp } };

            var at = _now();
            var stamp = GameFolderBackups.Stamp(at);
            for (var bump = 1; plan.Files.Any(fp => File.Exists(GameFolderBackups.PathFor(fp.FullPath, GameFolderBackups.Web, stamp))) && bump < 10000; bump++)
                stamp = GameFolderBackups.Stamp(at.AddMilliseconds(bump));
            var backedUp = new List<FilePlan>();
            try
            {
                foreach (var fp in plan.Files)
                {
                    File.WriteAllBytes(GameFolderBackups.PathFor(fp.FullPath, GameFolderBackups.Web, stamp), fp.Before);
                    backedUp.Add(fp);
                }
            }
            catch (Exception e)
            {
                foreach (var fp in backedUp) TryDelete(GameFolderBackups.PathFor(fp.FullPath, GameFolderBackups.Web, stamp));
                return new GameCabChangeResponse { Status = "WriteFailed", Messages = { "Couldn't make the backup (" + e.GetType().Name + "). Nothing was changed." } };
            }

            var written = new List<FilePlan>();
            string? failure = null;
            foreach (var fp in plan.Files)
            {
                try
                {
                    WriteAtomically(fp.FullPath, fp.After);
                    written.Add(fp);
                    AfterWriteForTests?.Invoke(fp.FullPath);
                    var back = File.ReadAllBytes(fp.FullPath);
                    failure = !back.AsSpan().SequenceEqual(fp.After) ? fp.Rel + " didn't read back as written" : fp.Verify(back);
                }
                catch (Exception e) { failure = fp.Rel + ": " + e.GetType().Name; written.Add(fp); }
                if (failure is not null) break;
            }
            if (failure is not null)
            {
                var restored = written.All(fp => TryRestore(fp.FullPath, fp.Before));
                _log.LogWarning("Game folder {Name}: save failed ({Why}); originals {Restored}", f!.Name, failure, restored ? "restored" : "NOT all restored");
                return new GameCabChangeResponse
                {
                    Status = "WriteFailed",
                    Messages = { "The read-back check failed (" + failure + "). " + (restored ? "Every file was put back as it was." : "Some files couldn't be put back; the backups end in .bak-web-" + stamp + ".") },
                    Cab = View(f, CardServers()),
                };
            }
            foreach (var fp in plan.Files) GameFolderBackups.Prune(fp.FullPath);
            _log.LogInformation("Game folder {Name}: saved {Changes}; backup .bak-web-{Stamp}", f!.Name,
                string.Join("; ", plan.Files.Select(fp => fp.Rel.Replace('\\', '/') + " (" + string.Join(", ", fp.Keys.Distinct()) + ")")), stamp);
            return new GameCabChangeResponse
            {
                Success = true, Status = "Ok", Changes = plan.Files.SelectMany(x => x.Lines).ToList(),
                Messages = { "Saved. Backups were made first; Undo puts them back." }, Cab = View(f, CardServers()),
            };
        }
    }

    public GameCabChangeResponse Undo(string? name)
    {
        var (f, root, err) = Find(name);
        if (err is not null) return err;
        lock (_write)
        {
            var running = _check.Running(root!);
            if (running is not null)
                return new GameCabChangeResponse { Status = "Running", Running = running, Messages = { "Close this cab first: " + running + ". Nothing was changed." }, Cab = View(f!, CardServers()) };
            var stamp = LatestStamp(root!);
            if (stamp is null) return new GameCabChangeResponse { Status = "NoBackup", Messages = { "There's no saved change to undo." }, Cab = View(f!, CardServers()) };
            var targets = EditableFiles.Select(rel => Path.Combine(root!, rel))
                .Where(p => File.Exists(GameFolderBackups.PathFor(p, GameFolderBackups.Web, stamp))).ToList();
            foreach (var p in targets)
                if (WriteProblem(root!, p) is { } wp) return new GameCabChangeResponse { Status = "WriteFailed", Messages = { wp } };
            var now = GameFolderBackups.Stamp(_now());
            var current = new Dictionary<string, byte[]?>();
            foreach (var p in targets)
            {
                current[p] = File.Exists(p) ? File.ReadAllBytes(p) : null;
                if (current[p] is { } cur) File.WriteAllBytes(GameFolderBackups.PathFor(p, GameFolderBackups.PreUndo, now), cur);
            }
            var done = new List<string>();
            string? failure = null;
            foreach (var p in targets)
            {
                try
                {
                    var bytes = File.ReadAllBytes(GameFolderBackups.PathFor(p, GameFolderBackups.Web, stamp));
                    WriteAtomically(p, bytes);
                    done.Add(p);
                    if (!File.ReadAllBytes(p).AsSpan().SequenceEqual(bytes)) failure = Path.GetFileName(p) + " didn't read back";
                }
                catch (Exception e) { failure = Path.GetFileName(p) + ": " + e.GetType().Name; done.Add(p); }
                if (failure is not null) break;
            }
            if (failure is not null)
            {
                foreach (var p in done) if (current[p] is { } cur) TryRestore(p, cur);
                return new GameCabChangeResponse { Status = "WriteFailed", Messages = { "Undo failed (" + failure + "); the files were put back as they were." }, Cab = View(f!, CardServers()) };
            }
            foreach (var p in targets)
            {
                try { File.Move(GameFolderBackups.PathFor(p, GameFolderBackups.Web, stamp), GameFolderBackups.PathFor(p, GameFolderBackups.Undone, stamp), true); } catch { }
                GameFolderBackups.Prune(p);
            }
            _log.LogInformation("Game folder {Name}: undid the save .bak-web-{Stamp} ({Files})", f!.Name, stamp,
                string.Join(", ", targets.Select(Path.GetFileName)));
            return new GameCabChangeResponse
            {
                Success = true, Status = "Ok", Cab = View(f, CardServers()),
                Messages = { $"Undid the change from {GameFolderBackups.ParseStamp(stamp):yyyy-MM-dd HH:mm:ss}." },
            };
        }
    }

    private static string? LatestStamp(string root) =>
        EditableFiles.SelectMany(rel => GameFolderBackups.Stamps(Path.Combine(root, rel), GameFolderBackups.Web))
            .OrderByDescending(s => s, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>Only the three known files inside the cab folder, never through a link.</summary>
    private static string? WriteProblem(string root, string file)
    {
        var full = Path.GetFullPath(file);
        var rel = Path.GetRelativePath(root, full);
        if (!EditableFiles.Any(e => string.Equals(e, rel, StringComparison.OrdinalIgnoreCase))) return "Only config.ini, lmnfig.ini and 29\\testmode_pcb.json are edited.";
        var ext = Path.GetExtension(full).ToLowerInvariant();
        if (ext is not (".ini" or ".json")) return "Only .ini and .json files are edited.";
        try
        {
            if (new FileInfo(full).LinkTarget is not null) return Path.GetFileName(full) + " is a link; it isn't edited.";
            var dir = new DirectoryInfo(Path.GetDirectoryName(full)!);
            if (dir.LinkTarget is not null && !string.Equals(Path.TrimEndingDirectorySeparator(dir.FullName), Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase))
                return "The 29 folder is a link; it isn't edited.";
        }
        catch (Exception) { }
        return null;
    }

    private static void WriteAtomically(string path, byte[] bytes)
    {
        var tmp = path + ".tmp-web";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, true);
    }

    private static bool TryRestore(string path, byte[] bytes)
    {
        try { WriteAtomically(path, bytes); return File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes); }
        catch (Exception) { return false; }
    }

    private static void TryDelete(string p) { try { File.Delete(p); } catch { } }

    // ---------- folder browser (operator only) ----------

    public GameBrowseResponse Browse(string? path)
    {
        if (!BrowseAllowed()) return new GameBrowseResponse { Status = "Off", Message = "Folder browsing is turned off (GameFolders.AllowBrowse)." };
        var r = new GameBrowseResponse { Success = true, Status = "Ok" };
        if (string.IsNullOrWhiteSpace(path))
        {
            r.Path = "";
            if (OperatingSystem.IsWindows())
            {
                foreach (var d in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable)
                            r.Entries.Add(new GameBrowseEntry { Name = d.Name, Path = d.RootDirectory.FullName });
                    }
                    catch { }
                }
            }
            else
            {
                r.Entries.Add(new GameBrowseEntry { Name = "/", Path = "/" });
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(home)) r.Entries.Add(new GameBrowseEntry { Name = home, Path = home });
            }
            return r;
        }
        var norm = GameFolderCheck.Normalize(path, out var problem);
        if (norm is null) return new GameBrowseResponse { Status = "Invalid", Message = problem };
        if (!Directory.Exists(norm)) return new GameBrowseResponse { Status = "Invalid", Message = "That folder doesn't exist." };
        r.Path = norm;
        r.Parent = Directory.GetParent(norm)?.FullName ?? "";
        try
        {
            foreach (var d in Directory.EnumerateDirectories(norm).Take(2000))
            {
                var n = Path.GetFileName(d);
                if (n.StartsWith('.') || n.StartsWith('$')) continue;
                try { if ((File.GetAttributes(d) & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue; } catch { continue; }
                r.Entries.Add(new GameBrowseEntry { Name = n, Path = d, LooksLikeGame = GameFolderCheck.LooksLikeGame(d) });
                if (r.Entries.Count >= 300) break;
            }
        }
        catch (Exception) { r.Message = "Some folders here can't be listed."; }
        r.Entries = r.Entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return r;
    }
}
