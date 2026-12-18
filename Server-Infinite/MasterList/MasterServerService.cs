using System.Text;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.MasterList;

/// <summary>
/// [exvs2-lobbies 2026-11-19] The operator's "Master server" panel (Settings and setup): view and save the MasterServer
/// section of server.json and the write-only key file. Callers must check <see cref="OperatorAccess"/> first.
/// Saving wakes the publisher, so switching on or off takes effect within seconds and needs no restart.
/// </summary>
public sealed class MasterServerService
{
    public const int NameMax = 40, RegionMax = 24, DescriptionMax = 160, UrlMax = 200;

    private readonly ServerJsonStore _store;
    private readonly IMasterHeartbeatSource _src;
    private readonly MasterPublisher _pub;
    private readonly string _baseDir;
    private readonly ILogger<MasterServerService>? _log;
    private readonly MasterConfigSyncService? _configSync;

    public MasterServerService(ServerJsonStore store, IMasterHeartbeatSource src, MasterPublisher pub, string baseDir, ILogger<MasterServerService>? log = null, MasterConfigSyncService? configSync = null)
    {
        _store = store;
        _src = src;
        _pub = pub;
        _baseDir = baseDir;
        _log = log;
        _configSync = configSync;
    }

    public MasterServerView View(bool isLoopback)
    {
        var cfg = _src.Config();
        var m = cfg.MasterServer;
        var st = _pub.Current;
        var problem = MasterPublisher.Problem(m, _baseDir, out _);
        var keySet = TryCred(m, out var id);
        return new MasterServerView
        {
            Enabled = m.Enabled, Url = m.Url ?? "", PublicName = m.PublicName ?? "",
            EffectiveName = (string.IsNullOrWhiteSpace(m.PublicName) ? cfg.ServerName : m.PublicName)?.Trim() ?? "",
            Region = m.Region ?? "", Description = m.Description ?? "", PublicEndpoint = m.PublicEndpoint ?? "",
            Listed = m.Listed, ShareLms = m.ShareLms, SharedQueues = m.SharedQueues, HeartbeatSeconds = m.HeartbeatSeconds,
            SyncConfig = m.SyncConfig,
            ConfigSync = BuildConfigSyncView(m),
            KeySet = keySet, KeyServerId = id, KeyFile = isLoopback ? MasterPublisher.KeyPath(_baseDir, m) : null,
            Phase = m.Enabled ? st.Phase : "off", LastOkUtc = st.LastOkUtc, LastAttemptUtc = st.LastAttemptUtc,
            LastError = m.Enabled ? st.LastError : null, ListedOnMaster = m.Enabled && st.Phase == "ok" && st.Listed, Warnings = st.Warnings,
            LatestServerVersion = st.LatestServerVersion, LatestGameDataVersion = st.LatestGameDataVersion,
            Problem = problem, PublicLmCount = m.ShareLms ? _src.PublicLms().Count : 0, ServerVersion = BuildInfo.Version,
            RegionCode = RegionCodes.Clean(cfg.RegionCode),
            Masters = MasterPublisher.Targets(m).Count > 1 ? MasterPublisher.Targets(m).Select(t =>
            {
                var ps = st.Masters.FirstOrDefault(x => string.Equals(x.Url, t.Url, StringComparison.OrdinalIgnoreCase));
                return new MasterServerView.MasterRow
                {
                    Url = t.Url, KeySet = MasterPublisher.ReadCredential(_baseDir, t.KeyFile, out _) is null,
                    KeyFile = isLoopback ? MasterPublisher.KeyPath(_baseDir, t.KeyFile) : null,
                    Phase = m.Enabled ? ps?.Phase ?? "pending" : "off", LastOkUtc = ps?.LastOkUtc,
                    LastError = m.Enabled ? ps?.LastError : null, Listed = ps is { Phase: "ok", Listed: true },
                };
            }).ToList() : new(),
            ExtraMasters = ExtraRows(m),
        };
    }

    /// <summary>[2026-11-20 F1] The extra masters (Urls) with the key file each one uses (as <see cref="MasterPublisher.Targets"/>).</summary>
    private List<MasterServerView.ExtraMasterRow> ExtraRows(MasterServerConfigurations m)
    {
        var rows = new List<MasterServerView.ExtraMasterRow>();
        foreach (var (url, kf) in ExtraKeyFiles(m))
        {
            var ok = MasterPublisher.ReadCredential(_baseDir, kf, out var cred) is null;
            rows.Add(new MasterServerView.ExtraMasterRow { Url = url, KeySet = ok, KeyServerId = ok ? cred?.Id : null });
        }
        return rows;
    }

    /// <summary>Each Urls entry (normalised, de-duplicated, max <see cref="MasterPublisher.MaxMasters"/> in all) with its key file.</summary>
    internal static List<(string Url, string KeyFile)> ExtraKeyFiles(MasterServerConfigurations m)
    {
        var targets = MasterPublisher.Targets(m);
        var main = MasterPublisher.TryMasterUri(m.Url, out var mu) ? mu.ToString().TrimEnd('/') : null;
        return targets.Where(t => !string.Equals(t.Url, main, StringComparison.OrdinalIgnoreCase)).Select(t => (t.Url, t.KeyFile)).ToList();
    }

    /// <summary>[2026-11-20 F1] Validate the Settings list of extra masters; writes their new keys and returns the
    /// Urls / KeyFiles to save (null + message on a problem). A removed master's key file is deleted.</summary>
    private (List<string> Urls, List<string> KeyFiles)? SaveExtra(List<ExtraMasterEdit> edits, MasterServerConfigurations before, string? mainUrl, List<string> msgs, out string? problem)
    {
        problem = null;
        var main = MasterPublisher.TryMasterUri(mainUrl, out var mu) ? mu.ToString().TrimEnd('/') : null;
        var old = ExtraKeyFiles(before).ToDictionary(x => x.Url, x => x.KeyFile, StringComparer.OrdinalIgnoreCase);
        var mainKey = string.IsNullOrWhiteSpace(before.KeyFile) ? "master_server.key" : before.KeyFile.Trim();
        // the main key file belongs to the main Url (with no main Url the first extra master keeps using it, as in Targets)
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (main is not null) reserved.Add(mainKey);
        var plan = new List<(string Url, string KeyFile, byte[]? Cred)>();
        foreach (var e in edits)
        {
            var raw = (e.Url ?? "").Trim();
            if (raw.Length == 0 && string.IsNullOrWhiteSpace(e.Credential)) continue;   // an empty row
            if (raw.Length > UrlMax || !MasterPublisher.TryMasterUri(raw, out var u)) { problem = "Each extra master's address must be an http:// or https:// URL."; return null; }
            var url = u.ToString().TrimEnd('/');
            if (string.Equals(url, main, StringComparison.OrdinalIgnoreCase) || plan.Any(p => string.Equals(p.Url, url, StringComparison.OrdinalIgnoreCase)))
            { problem = "That master is in the list twice."; return null; }
            byte[]? cred = null;
            if (!string.IsNullOrWhiteSpace(e.Credential))
            {
                if (!MasterSigning.TryParseCredential(e.Credential, out _, out _)) { problem = "That doesn't look like a master server key (it should look like srv-xxxxxxxxxx:...)."; return null; }
                cred = Encoding.UTF8.GetBytes("# EXVS2 master server credential - keep private\n" + e.Credential.Trim() + "\n");
            }
            var kf = old.TryGetValue(url, out var was) && !reserved.Contains(was) ? was : null;
            plan.Add((url, kf ?? "", cred));
            if (kf is not null) reserved.Add(kf);
        }
        if (plan.Count > MasterPublisher.MaxMasters - 1) { problem = $"Up to {MasterPublisher.MaxMasters - 1} extra masters."; return null; }
        for (var i = 0; i < plan.Count; i++)
        {
            if (plan[i].KeyFile.Length > 0) continue;
            var n = 2; while (reserved.Contains($"master_server.{n}.key")) n++;
            reserved.Add($"master_server.{n}.key");
            plan[i] = (plan[i].Url, $"master_server.{n}.key", plan[i].Cred);
        }
        foreach (var p in plan)
            if (p.Cred is not null) { WritePrivate(MasterPublisher.KeyPath(_baseDir, p.KeyFile), p.Cred); msgs.Add("Key saved for an extra master."); }
        foreach (var kv in old)
            if (!plan.Any(p => string.Equals(p.KeyFile, kv.Value, StringComparison.OrdinalIgnoreCase)) &&
                !string.Equals(kv.Value, mainKey, StringComparison.OrdinalIgnoreCase))
            {
                var path = MasterPublisher.KeyPath(_baseDir, kv.Value);
                if (File.Exists(path)) { File.Delete(path); msgs.Add("Removed the key of a master taken off the list."); }
            }
        return (plan.Select(p => p.Url).ToList(), plan.Select(p => p.KeyFile).ToList());
    }

    private bool TryCred(MasterServerConfigurations m, out string? id)
    {
        id = null;
        try
        {
            var p = MasterPublisher.KeyPath(_baseDir, m);
            if (!File.Exists(p) || !MasterSigning.TryParseCredential(File.ReadAllText(p), out var sid, out _)) return false;
            id = sid;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private MasterServerSaveResponse Fail(string status, string msg, bool isLoopback) =>
        new() { Success = false, Status = status, Messages = { msg }, View = View(isLoopback) };

    /// <summary>"host:port" or an http(s) base URL; no user, query or fragment.</summary>
    public static string? EndpointProblem(string? raw)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0) return null;
        if (s.Length > UrlMax) return "The public address is too long.";
        var u = s.Contains("://", StringComparison.Ordinal) ? s : "http://" + s;
        if (!Uri.TryCreate(u, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.Host.Length == 0)
            return "The public address must look like http://your-host:28080.";
        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0) return "The public address must not contain a user name, query or #.";
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.Length > 0 && !path.Equals("/match", StringComparison.OrdinalIgnoreCase)) return "Use the server's base address (no path), e.g. http://your-host:28080.";
        return null;
    }

    private static string Clean(string s, int max)
    {
        var t = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return t.Length > max ? t[..max] : t;
    }

    public MasterServerSaveResponse Save(MasterServerSettingsRequest r, bool isLoopback)
    {
        if (r.Url is { } url && url.Trim().Length > 0 && (url.Trim().Length > UrlMax || !MasterPublisher.TryMasterUri(url, out _)))
            return Fail("Invalid", "The master server address must be an http:// or https:// URL.", isLoopback);
        if (EndpointProblem(r.PublicEndpoint) is { } ep) return Fail("Invalid", ep, isLoopback);
        if (r.HeartbeatSeconds is { } hs && (hs < 10 || hs > 300)) return Fail("Invalid", "Heartbeat must be 10 to 300 seconds.", isLoopback);
        byte[]? credBytes = null;
        if (!string.IsNullOrWhiteSpace(r.Credential))
        {
            if (!MasterSigning.TryParseCredential(r.Credential, out _, out _))
                return Fail("Invalid", "That doesn't look like a master server key (it should look like srv-xxxxxxxxxx:...).", isLoopback);
            credBytes = Encoding.UTF8.GetBytes("# EXVS2 master server credential - keep private\n" + r.Credential.Trim() + "\n");
        }

        var before = _src.Config().MasterServer;
        var keyPath = MasterPublisher.KeyPath(_baseDir, before);
        var msgs = new List<string>();
        (List<string> Urls, List<string> KeyFiles)? extra = null;
        try
        {
            if (credBytes is not null) { WritePrivate(keyPath, credBytes); msgs.Add("Server key saved."); }
            else if (r.ClearCredential && File.Exists(keyPath)) { File.Delete(keyPath); msgs.Add("Server key removed."); }
            if (r.ExtraMasters is not null)
            {
                extra = SaveExtra(r.ExtraMasters, before, r.Url?.Trim() ?? before.Url, msgs, out var xp);
                if (extra is null) return Fail("Invalid", xp!, isLoopback);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("WriteFailed", "Could not write the key file: " + ex.Message, isLoopback);
        }

        // Would the new settings be complete? Turning on is refused until they are.
        var next = new MasterServerConfigurations
        {
            Enabled = r.Enabled ?? before.Enabled, Url = r.Url?.Trim() ?? before.Url, KeyFile = before.KeyFile,
            Urls = extra?.Urls ?? before.Urls, KeyFiles = extra?.KeyFiles ?? before.KeyFiles,
            PublicEndpoint = r.PublicEndpoint?.Trim() ?? before.PublicEndpoint,
        };
        var turningOn = r.Enabled == true && !before.Enabled;
        var problem = MasterPublisher.Problem(next, _baseDir, out _);
        var enable = r.Enabled ?? before.Enabled;
        if (enable && problem is not null)
        {
            if (turningOn) msgs.Add("Not switched on yet: " + problem);
            enable = false;
        }

        var res = _store.Update(s =>
        {
            var o = ServerJsonStore.Obj(s, "MasterServer");
            o["Enabled"] = enable;
            if (r.Url is not null) o["Url"] = r.Url.Trim().TrimEnd('/');
            if (r.PublicName is not null) o["PublicName"] = Clean(r.PublicName, NameMax);
            if (r.Region is not null) o["Region"] = Clean(r.Region, RegionMax);
            if (r.Description is not null) o["Description"] = Clean(r.Description, DescriptionMax);
            if (r.PublicEndpoint is not null) o["PublicEndpoint"] = r.PublicEndpoint.Trim().TrimEnd('/');
            if (r.Listed is { } l) o["Listed"] = l;
            if (r.ShareLms is { } sl) o["ShareLms"] = sl;
            if (r.SharedQueues is { } sq) o["SharedQueues"] = sq;
            if (r.HeartbeatSeconds is { } h) o["HeartbeatSeconds"] = h;
            if (r.SyncConfig is { } sc) o["SyncConfig"] = sc;
            if (o["KeyFile"] is null) o["KeyFile"] = "master_server.key";
            if (extra is { } x)
            {
                if (x.Urls.Count == 0) { o.Remove("Urls"); o.Remove("KeyFiles"); }
                else
                {
                    o["Urls"] = new System.Text.Json.Nodes.JsonArray(x.Urls.Select(u => (System.Text.Json.Nodes.JsonNode?)u).ToArray());
                    o["KeyFiles"] = new System.Text.Json.Nodes.JsonArray(x.KeyFiles.Select(u => (System.Text.Json.Nodes.JsonNode?)u).ToArray());
                }
            }
        });
        if (!res.Ok) return Fail("WriteFailed", res.Error!, isLoopback);
        if (enable && !before.Enabled) msgs.Add("Publishing to the master server. It shows up in the list after the first heartbeat.");
        else if (!enable && before.Enabled) msgs.Add("Publishing stopped; this server leaves the master list.");
        else msgs.Add("Master server settings saved.");
        _log?.LogInformation("master server settings saved (publishing {State}); backup {Backup}", enable ? "on" : "off", res.BackupName);
        _pub.Wake();
        if (r.SyncConfig == false) _configSync?.ApplyOptOutImmediately();
        else _configSync?.Wake();
        return new MasterServerSaveResponse { Success = !(turningOn && !enable), Status = turningOn && !enable ? "Incomplete" : "Ok", Messages = msgs, View = View(isLoopback) };
    }

    private MasterConfigSyncView BuildConfigSyncView(MasterServerConfigurations m)
    {
        var cs = _configSync?.Current;
        var primaryUrl = MasterPublisher.Targets(m).FirstOrDefault()?.Url;
        if (cs is null)
        {
            return new MasterConfigSyncView
            {
                Enabled = m.SyncConfig,
                Phase = !m.SyncConfig ? "off" : primaryUrl is null ? "no_master" : "ok",
                MasterUrl = primaryUrl,
            };
        }
        return new MasterConfigSyncView
        {
            Enabled = m.SyncConfig,
            Phase = !m.SyncConfig ? "off" : primaryUrl is null ? "no_master" : cs.Phase,
            MasterUrl = cs.MasterUrl ?? primaryUrl,
            LastSyncUtc = cs.LastSyncUtc,
            LastAttemptUtc = cs.LastAttemptUtc,
            LastError = m.SyncConfig ? cs.LastError : null,
            Version = m.SyncConfig ? cs.Version : 0,
            Hash = m.SyncConfig ? cs.Hash : null,
            UpdatedAtUtc = m.SyncConfig ? cs.UpdatedAtUtc : null,
            AppliedKeys = m.SyncConfig ? cs.AppliedKeys : new(),
        };
    }

    public MasterServerSaveResponse ToggleConfigSync(bool enabled, bool isLoopback)
    {
        var res = _store.Update(s =>
        {
            var o = ServerJsonStore.Obj(s, "MasterServer");
            o["SyncConfig"] = enabled;
        });
        if (!res.Ok) return Fail("WriteFailed", res.Error!, isLoopback);
        if (!enabled) _configSync?.ApplyOptOutImmediately();
        else _configSync?.Wake();
        var msg = enabled
            ? "Master config sync enabled. Shared settings will sync from the configured master server."
            : "Master config sync disabled. Using local server.json settings.";
        _log?.LogInformation("master config sync {State}; backup {Backup}", enabled ? "enabled" : "disabled", res.BackupName);
        return new MasterServerSaveResponse { Success = true, Status = "Ok", Messages = { msg }, View = View(isLoopback) };
    }

    public async Task<MasterServerSaveResponse> SyncConfigNowAsync(bool isLoopback, CancellationToken ct = default)
    {
        if (_configSync is not null)
            await _configSync.SyncOnceAsync(ct);
        var v = View(isLoopback);
        var msg = v.ConfigSync.Phase switch
        {
            "ok" => $"Synced shared config from master (v{v.ConfigSync.Version}, {v.ConfigSync.AppliedKeys.Count} setting(s)).",
            "off" => "Master config sync is turned off.",
            "no_master" => "No master server URL is configured.",
            "fallback" => "Master unreachable; using last-synced config. " + (v.ConfigSync.LastError ?? ""),
            _ => "Sync failed; using local config. " + (v.ConfigSync.LastError ?? ""),
        };
        return new MasterServerSaveResponse { Success = v.ConfigSync.Phase is "ok" or "off" or "no_master", Status = v.ConfigSync.Phase, Messages = { msg }, View = v };
    }

    public MasterServerSaveResponse PublishNow(bool isLoopback)
    {
        _pub.Wake();
        return new MasterServerSaveResponse { Success = true, Status = "Ok", Messages = { "Sending a heartbeat now." }, View = View(isLoopback) };
    }

    internal static void WritePrivate(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        if (!OperatingSystem.IsWindows())
        {
            using (File.Create(tmp)) { }
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, overwrite: true);
    }
}
