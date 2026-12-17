using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using ServerInfinite.Common.Enum;
using ServerInfinite.LmRelay;
using ServerInfinite.Models.Config;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Operator;

/// <summary>
/// [exvs2-lobbies 2026-11-18] The operator's setup and settings (docs/WEBUI-LAUNCHER-PARITY.md). Writes go through
/// <see cref="ServerJsonStore"/> (validate, back up, write). Settings the running server reads per request are applied
/// live by updating the bound config object; a rotated tag secret is applied live (middleware and outbound /tag clients).
/// The rest (matchmaker URL) say "restart needed".
/// Callers must check <see cref="OperatorAccess"/> first; this class never touches card data.
/// </summary>
public sealed class OperatorSettingsService
{
    public const string TagSecretEnvVar = "CardServerConfig__OnlineTag__TagSecret";
    public const int ServerNameMax = 40;
    public static readonly string[] Steps = { "name", "keys", "images", "games", "master", "federation", "matchmaking", "card", "lm", "test", "tagsecret", "connfilter" };
    public static readonly string[] Days = { "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday" };

    // Names shown in RestartNeeded / Applied.
    public const string RMatchmaker = "Matchmaking server", RTagSecret = "Online tag secret", RConnFilter = "Connection filter";

    private readonly ServerJsonStore _store;
    private readonly CardServerConfig _live;
    private readonly OperatorAccess _access;
    private readonly ServerBrowserService? _browser;
    private readonly OutboundTagSecret? _outbound;
    private readonly IImageLabeler _labeler;
    private readonly ILogger<OperatorSettingsService> _log;
    private readonly string _connAtStart;
    private readonly (string match, string stun, bool enabled, string secret) _atStart;

    public OperatorSettingsService(ServerJsonStore store, IOptions<CardServerConfig> live, OperatorAccess access,
        IImageLabeler labeler, ILogger<OperatorSettingsService> log, ServerBrowserService? browser = null,
        OutboundTagSecret? outbound = null)
    {
        _store = store;
        _live = live.Value;
        _access = access;
        _labeler = labeler;
        _log = log;
        _browser = browser;
        _outbound = outbound;
        CardServerConfig? file = null;
        try { file = store.ReadConfig(); } catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException) { }
        file ??= _live;
        _atStart = (file.OnlineMatching.MatchUrl ?? "", file.OnlineMatching.StunHost ?? "", file.OnlineMatching.Enabled, file.OnlineTag.TagSecret ?? "");
        _connAtStart = System.Text.Json.JsonSerializer.Serialize(ConnView(file));
    }

    public bool SetupCompleted => _live.WebSetup.Completed;

    private static ServerInfinite.MasterList.RegionSuggest.Suggestion Suggest(CardServerConfig f) =>
        ServerInfinite.MasterList.RegionSuggest.Offline(f, ServerInfinite.MasterList.RegionSuggest.SystemZone());

    public OperatorStatusResponse Status(IPAddress? remote, string? session)
    {
        var p = _access.Resolve(remote, session);
        return new()
        {
            IsOperator = p is not null,
            IsLoopback = OperatorAccess.FromServerPc(remote),
            PasswordSet = _access.PasswordSet,
            SetupCompleted = _live.WebSetup.Completed,
            NeedsFirstAdmin = _access.NeedsFirstAdmin,
            LegacyPasswordSet = _access.LegacyPasswordSet,
            FromThisPc = OperatorAccess.IsLoopbackAddress(remote),
            Username = p?.Username ?? "",
            IsAdmin = p?.IsAdmin == true,
            Permissions = p is null ? new() : OperatorPermissions.All.Where(p.Can).ToList(),
            ServerName = _live.ServerName ?? "",
            ServerVersion = ServerInfinite.Matchmaking.BuildInfo.Version,
        };
    }

    /// <summary>[2026-12-17 server accounts] Once the first admin account exists the old single operator password is
    /// retired: removed from server.json (with the usual backup) and from the running config.</summary>
    public bool RetireLegacyPassword()
    {
        if (string.IsNullOrEmpty(_live.WebSetup.OperatorPasswordHash)) return true;
        var res = _store.Update(s => ServerJsonStore.Obj(s, "WebSetup")["OperatorPasswordHash"] = "");
        _live.WebSetup.OperatorPasswordHash = "";
        if (!res.Ok) _log.LogWarning("OPERATOR couldn't remove the old operator password from server.json: {Error}", res.Error);
        else _log.LogInformation("OPERATOR the old operator password was retired (accounts are used now)");
        return res.Ok;
    }

    public OperatorSettingsView View(bool isLoopback)
    {
        var f = _store.ReadConfig();
        var m = f.OnlineMatching;
        var servers = f.LmBrowser.ServerBrowser.Servers ?? new();
        return new OperatorSettingsView
        {
            ServerName = f.ServerName ?? "",
            MatchUrl = m.MatchUrl ?? "",
            MatchIsBuiltin = string.IsNullOrWhiteSpace(m.MatchUrl),
            MatchServerName = servers.FirstOrDefault(s => SameMatchmaker(s.Url, m.MatchUrl))?.Name,
            OnlineMatchingEnabled = m.Enabled,
            TagSecretSet = !string.IsNullOrEmpty(f.OnlineTag.TagSecret) || TagSecretFromEnvironment,
            TagSecretFromEnvironment = TagSecretFromEnvironment,
            CanGenerateTagSecret = string.IsNullOrWhiteSpace(m.MatchUrl) && !TagSecretFromEnvironment,
            ImagesFolder = f.WebSetup.ImagesFolder ?? "",
            PasswordSet = _access.AccountsExist,
            LoopbackIsOperator = f.WebSetup.LoopbackIsOperator,
            IsLoopback = isLoopback,
            SetupCompleted = f.WebSetup.Completed,
            StepsDone = f.WebSetup.StepsDone?.Distinct().ToList() ?? new(),
            Servers = servers.Select(s => new OperatorServerEntry
            {
                Name = s.Name, Url = s.Url, Region = s.Region ?? "",
                TagSecretSet = SecretSetFor(f, OriginKeyOrBuiltin(s.Url)),
            }).ToList(),
            TagSecretOrigins = SecretOrigins(f),
            Game = new OperatorGameSettings
            {
                TrainingMinutes = f.GameConfigurations.TrainingMinutes,
                Fes = Days.ToDictionary(d => d, d => FesOf(f.GameConfigurations.FesConfigurations, d).ToString()),
                FesTypes = Enum.GetNames<FesType>().ToList(),
                ThresholdDelayedRtt = f.LoadBlackList.ThresholdDelayedRtt,
                ThresholdDelayedFrame = f.LoadBlackList.ThresholdDelayedFrame,
            },
            ConnFilter = ConnView(f),
            RestartNeeded = RestartNeeded(f),
            RegionCode = Exvs2.Master.Protocol.RegionCodes.Clean(f.RegionCode),
            RegionSuggestion = Suggest(f).Code,
            RegionSuggestionSource = Suggest(f).Source,
            RegionSuggestionDetail = Suggest(f).Detail,
            Regions = Exvs2.Master.Protocol.RegionCodes.All.Select(x => new OperatorRegionOption { Code = x.Code, Name = x.Name, Covers = x.Covers }).ToList(),
            LabelerAvailable = _labeler.Available,
        };
    }

    // [2026-11-20 quality] the matchmaker reads ConnectionFilter at start, so a change needs a restart
    private static OperatorConnFilterSettings ConnView(CardServerConfig f)
    {
        var c = f.ConnectionFilter;
        return new OperatorConnFilterSettings
        {
            Enabled = c.Enabled, RequireVerifiedWired = c.RequireVerifiedWired, WidenSteps = c.Steps().ToList(),
            AllowNeverWiden = c.AllowNeverWiden, BarsFilterEnabled = c.Bars.FilterEnabled, ShowBarsOnPlayerList = c.Bars.ShowOnPlayerList,
            MaxPairRttMs = c.MaxPairRttMs, Rtt5Ms = c.Bars.Rtt5Ms, Rtt4Ms = c.Bars.Rtt4Ms, Rtt3Ms = c.Bars.Rtt3Ms, Rtt2Ms = c.Bars.Rtt2Ms,
            ProbePort = c.Probe.Port,
            PingTiebreak = c.PingTiebreak, PingTiebreakBucketMs = c.PingTiebreakBucketMs, PingTiebreakMaxWaitSeconds = c.PingTiebreakMaxWaitSeconds,
            PingAwarePairing = c.PingAwarePairing, PingAwareStartMs = c.PingAwareStartMs, PingAwareRelaxMsPerSecond = c.PingAwareRelaxMsPerSecond,
            PingAwareMaxMs = c.PingAwareMaxMs, PingAwareMaxWaitSeconds = c.PingAwareMaxWaitSeconds,
            QualityFallback = c.QualityFallback, QualityFallbackSeconds = c.QualityFallbackSeconds,
        };
    }

    public static string? ConnFilterProblem(OperatorConnFilterSettings c)
    {
        if (c.WidenSteps.Count > 4) return "Use at most 4 widening steps.";
        if (c.WidenSteps.Any(s => s <= 0 || s > 3600)) return "Each widening step must be between 1 and 3600 seconds.";
        for (var i = 1; i < c.WidenSteps.Count; i++)
            if (c.WidenSteps[i] <= c.WidenSteps[i - 1]) return "Widening steps must go up (for example 60, 120).";
        if (c.MaxPairRttMs is < 0 or > 1000) return "Max pair RTT must be 0 (off) to 1000 ms.";
        if (c.PingTiebreakBucketMs is < 1 or > 500) return "Ping tiebreak bucket must be 1 to 500 ms.";
        if (c.PingTiebreakMaxWaitSeconds is < 0 or > 3600) return "Ping tiebreak max wait must be 0 (no cap) to 3600 seconds.";
        if (c.PingAwareStartMs is < 1 or > 1000) return "Ping-aware first cap must be 1 to 1000 ms.";
        if (c.PingAwareRelaxMsPerSecond is < 0 or > 100) return "Ping-aware relax rate must be 0 to 100 ms per second.";
        if (c.PingAwareMaxMs is < 0 or > 2000) return "Ping-aware cap must be 0 (none) to 2000 ms.";
        if (c.PingAwareMaxWaitSeconds is < 0 or > 3600) return "Ping-aware max wait must be 0 (never drop the cap) to 3600 seconds.";
        if (c.QualityFallbackSeconds is < 0 or > 120) return "Quality fallback wait must be 0 to 120 seconds.";
        if (!(c.Rtt5Ms > 0 && c.Rtt5Ms < c.Rtt4Ms && c.Rtt4Ms < c.Rtt3Ms && c.Rtt3Ms < c.Rtt2Ms && c.Rtt2Ms <= 1000))
            return "Bar RTT limits must go up: 5 bars < 4 bars < 3 bars < 2 bars (at most 1000 ms).";
        return null;
    }

    /// <summary>Tests can replace this so an environment-variable refusal can be checked without mutating the process environment.</summary>
    internal Func<string, string?> TagSecretEnvReader { get; set; } = static name => Environment.GetEnvironmentVariable(name);

    private bool TagSecretFromEnvironment => !string.IsNullOrEmpty(TagSecretEnvReader(TagSecretEnvVar));

    private List<string> RestartNeeded(CardServerConfig f)
    {
        var r = new List<string>();
        if ((f.OnlineMatching.MatchUrl ?? "") != _atStart.match || (f.OnlineMatching.StunHost ?? "") != _atStart.stun || f.OnlineMatching.Enabled != _atStart.enabled)
            r.Add(RMatchmaker);
        // TagSecret is applied live (SecurityGuardMiddleware + OutboundTagSecret); a matchmaker URL change still needs a restart.
        if (System.Text.Json.JsonSerializer.Serialize(ConnView(f)) != _connAtStart) r.Add(RConnFilter);
        return r;
    }

    // ---------- saving ----------

    public OperatorSaveResponse Save(OperatorSettingsRequest r, bool isLoopback) => Save(r, isLoopback, null);

    // markStep: a setup step recorded in the same write, so one save makes one backup.
    private OperatorSaveResponse Save(OperatorSettingsRequest r, bool isLoopback, string? markStep)
    {
        var msgs = new List<string>();
        var applied = new List<string>();
        var problem = Validate(r, isLoopback, out var match);
        if (problem is not null) return Fail("Invalid", problem);

        var res = _store.Update(s =>
        {
            if (r.ServerName is not null) s["ServerName"] = r.ServerName.Trim();
            if (r.RegionCode is not null) s["RegionCode"] = Exvs2.Master.Protocol.RegionCodes.Clean(r.RegionCode);
            if (match is { } mm)
            {
                var om = ServerJsonStore.Obj(s, "OnlineMatching");
                var oldUrl = om["MatchUrl"]?.GetValue<string>() ?? "";
                var oldSecret = ServerJsonStore.Obj(s, "OnlineTag")["TagSecret"]?.GetValue<string>() ?? "";
                if (!string.IsNullOrEmpty(oldSecret)) SetMappedSecret(s, OriginKeyOrBuiltin(oldUrl), oldSecret);
                om["MatchUrl"] = mm.url;
                if (mm.url.Length > 0)
                {
                    om["Enabled"] = true;
                    if (mm.stun is not null) om["StunHost"] = mm.stun;
                }
                // Use the secret stored for the new matchmaker (or clear). A TagSecret in this request is applied after.
                if (string.IsNullOrEmpty(r.TagSecret) && !r.ClearTagSecret)
                    ServerJsonStore.Obj(s, "OnlineTag")["TagSecret"] = MappedSecret(s, OriginKeyOrBuiltin(mm.url));
            }
            var secretOrigin = SecretOrigin(s, r, match?.url);
            if (r.ClearTagSecret)
            {
                SetMappedSecret(s, secretOrigin, "");
                if (SameOrigin(s, secretOrigin)) ServerJsonStore.Obj(s, "OnlineTag")["TagSecret"] = "";
            }
            else if (!string.IsNullOrEmpty(r.TagSecret))
            {
                var secret = r.TagSecret.Trim();
                SetMappedSecret(s, secretOrigin, secret);
                if (SameOrigin(s, secretOrigin)) ServerJsonStore.Obj(s, "OnlineTag")["TagSecret"] = secret;
            }
            var ws = ServerJsonStore.Obj(s, "WebSetup");
            if (r.ImagesFolder is not null) ws["ImagesFolder"] = r.ImagesFolder.Trim();
            var gc = ServerJsonStore.Obj(s, "GameConfigurations");
            if (r.TrainingMinutes is { } tm) gc["TrainingMinutes"] = tm;
            if (r.Fes is { Count: > 0 })
            {
                var fes = ServerJsonStore.Obj(gc, "FesConfigurations");
                foreach (var (day, type) in r.Fes) fes[CanonDay(day)! + "Type"] = Enum.Parse<FesType>(type, true).ToString();
            }
            var bl = ServerJsonStore.Obj(s, "LoadBlackList");
            if (r.ThresholdDelayedRtt is { } rtt) bl["ThresholdDelayedRtt"] = rtt;
            if (r.ThresholdDelayedFrame is { } fr) bl["ThresholdDelayedFrame"] = fr;
            if (bl.Count == 0) s.Remove("LoadBlackList");
            if (r.ConnFilter is { } cf)
            {
                var o = ServerJsonStore.Obj(s, "ConnectionFilter");
                o["Enabled"] = cf.Enabled;
                o["RequireVerifiedWired"] = cf.RequireVerifiedWired;
                // [0] = never widen (an empty array would fall back to the default steps)
                var steps = new JsonArray();
                foreach (var x in cf.WidenSteps.DefaultIfEmpty(0)) steps.Add(x);
                o["WidenSteps"] = steps;
                o["AllowNeverWiden"] = cf.AllowNeverWiden;
                o["MaxPairRttMs"] = cf.MaxPairRttMs;
                o["PingTiebreak"] = cf.PingTiebreak;
                o["PingTiebreakBucketMs"] = cf.PingTiebreakBucketMs;
                o["PingTiebreakMaxWaitSeconds"] = cf.PingTiebreakMaxWaitSeconds;
                o["PingAwarePairing"] = cf.PingAwarePairing;
                o["PingAwareStartMs"] = cf.PingAwareStartMs;
                o["PingAwareRelaxMsPerSecond"] = cf.PingAwareRelaxMsPerSecond;
                o["PingAwareMaxMs"] = cf.PingAwareMaxMs;
                o["PingAwareMaxWaitSeconds"] = cf.PingAwareMaxWaitSeconds;
                o["QualityFallback"] = cf.QualityFallback;
                o["QualityFallbackSeconds"] = cf.QualityFallbackSeconds;
                var b = ServerJsonStore.Obj(o, "Bars");
                b["FilterEnabled"] = cf.BarsFilterEnabled;
                b["ShowOnPlayerList"] = cf.ShowBarsOnPlayerList;
                b["Rtt5Ms"] = cf.Rtt5Ms; b["Rtt4Ms"] = cf.Rtt4Ms; b["Rtt3Ms"] = cf.Rtt3Ms; b["Rtt2Ms"] = cf.Rtt2Ms;
            }
            if (markStep is not null) MarkStep(s, markStep);
        });
        if (!res.Ok) return Fail("WriteFailed", res.Error!);

        // InUse on the server browser follows the *saved* matchmaker (a restart is still needed for /tag clients).
        if (match is not null)
            _browser?.Reload(res.Config!.LmBrowser.ServerBrowser, res.Config.OnlineMatching.MatchUrl);

        // Live where the running server reads the value per request.
        if (r.ServerName is not null) { _live.ServerName = r.ServerName.Trim(); applied.Add("Server name"); }
        if (r.RegionCode is not null) { _live.RegionCode = Exvs2.Master.Protocol.RegionCodes.Clean(r.RegionCode); applied.Add("Region"); }
        if (r.ImagesFolder is not null) { _live.WebSetup.ImagesFolder = r.ImagesFolder.Trim(); applied.Add("Images folder"); }
        if (r.TrainingMinutes is { } tm2) { _live.GameConfigurations.TrainingMinutes = tm2; applied.Add("Training minutes"); }
        if (r.Fes is { Count: > 0 })
        {
            foreach (var (day, type) in r.Fes) SetFes(_live.GameConfigurations.FesConfigurations, CanonDay(day)!, Enum.Parse<FesType>(type, true));
            applied.Add("Event (Fes) days");
        }
        if (r.ThresholdDelayedRtt is { } rtt2) { _live.LoadBlackList.ThresholdDelayedRtt = rtt2; applied.Add("Online RTT limit"); }
        if (r.ThresholdDelayedFrame is { } fr2) { _live.LoadBlackList.ThresholdDelayedFrame = fr2; applied.Add("Online delay limit"); }
        ApplyLiveTagSecret(res.Config!.OnlineTag.TagSecret ?? "", applied);
        if (match is not null) msgs.Add(match.Value.url.Length == 0 ? "Matchmaking: built-in (this server)." : "Matchmaking server saved.");
        if (match?.warn is { } w) msgs.Add(w);
        if (r.ClearTagSecret) msgs.Add("Online tag secret cleared.");
        else if (!string.IsNullOrEmpty(r.TagSecret))
            msgs.Add(TagSecretFromEnvironment
                ? "Online tag secret saved in server.json. It is never shown again."
                : "Online tag secret saved. It is never shown again. The running server is using it now.");
        else if (match is not null)
            msgs.Add(string.IsNullOrEmpty(res.Config!.OnlineTag.TagSecret)
                ? "No online tag secret is stored for this server yet."
                : "The stored online tag secret for this server will be used after a restart.");
        if (!string.IsNullOrEmpty(r.TagSecret) || r.ClearTagSecret)
            if (TagSecretFromEnvironment) msgs.Add($"Note: the {TagSecretEnvVar} environment variable is set and wins over server.json.");

        _log.LogInformation("Operator settings saved ({Applied}); backup {Backup}", string.Join(", ", applied.DefaultIfEmpty("file only")), res.BackupName);
        var view = View(isLoopback);
        return new OperatorSaveResponse
        {
            Success = true, Status = "Ok", Messages = msgs, Applied = applied, RestartNeeded = view.RestartNeeded, Backup = res.BackupName, Settings = view,
        };
    }

    private string? Validate(OperatorSettingsRequest r, bool isLoopback, out (string url, string? stun, string? warn)? match)
    {
        match = null;
        if (r.ConnFilter is { } cfv && ConnFilterProblem(cfv) is { } cfp) return cfp;
        if (!string.IsNullOrWhiteSpace(r.RegionCode) && Exvs2.Master.Protocol.RegionCodes.Clean(r.RegionCode).Length == 0)
            return "Pick a region from the list (docs/REGIONS.md).";
        if (r.ServerName is { } n)
        {
            var t = n.Trim();
            if (t.Length > ServerNameMax) return $"The server name can be at most {ServerNameMax} characters.";
            if (t.Any(char.IsControl) || t.IndexOfAny(new[] { '<', '>' }) >= 0) return "The server name can't contain < > or control characters.";
        }
        if (!string.IsNullOrWhiteSpace(r.MatchServerName))
        {
            var entry = (_store.ReadConfig().LmBrowser.ServerBrowser.Servers ?? new())
                .FirstOrDefault(s => string.Equals(s.Name, r.MatchServerName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (entry is null) return "That server isn't in the server browser list.";
            if (!TryMatchUrl(entry.Url, out var u, out var stun, out var err)) return err;
            match = (u!, stun, PortWarning(u!));
        }
        else if (r.MatchUrl is not null)
        {
            if (r.MatchUrl.Trim().Length == 0) match = ("", null, null);
            else if (TryMatchUrl(r.MatchUrl, out var u, out var stun, out var err)) match = (u!, stun, PortWarning(u!));
            else return err;
        }
        if (!string.IsNullOrWhiteSpace(r.TagSecretServerName))
        {
            var entry = (_store.ReadConfig().LmBrowser.ServerBrowser.Servers ?? new())
                .FirstOrDefault(s => string.Equals(s.Name, r.TagSecretServerName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (entry is null) return "That server isn't in the server browser list.";
        }
        else if (!string.IsNullOrWhiteSpace(r.TagSecretUrl) && !TryMatchUrl(r.TagSecretUrl, out _, out _, out var tagUrlErr))
            return tagUrlErr;
        if (!r.ClearTagSecret && !string.IsNullOrEmpty(r.TagSecret))
        {
            var t = r.TagSecret.Trim();
            if (t.Length < 8 || t.Length > 256 || t.Any(char.IsControl)) return "The online tag secret must be 8-256 characters with no line breaks (paste it exactly as the matchmaker's operator gave it).";
        }
        if (!r.ClearTagSecret && string.IsNullOrEmpty(r.TagSecret)
            && (!string.IsNullOrWhiteSpace(r.TagSecretServerName) || !string.IsNullOrWhiteSpace(r.TagSecretUrl)))
            return "Paste the online tag secret, or clear it.";
        if (r.ImagesFolder is { } folder && folder.Trim().Length > 0)
        {
            var problem = FolderProblem(folder);
            if (problem is not null) return problem;
        }
        if (r.TrainingMinutes is > 60) return "Training minutes must be 0-60.";
        if (r.Fes is not null)
            foreach (var (day, type) in r.Fes)
            {
                if (CanonDay(day) is null) return "Unknown day: " + day;
                if (!Enum.TryParse<FesType>(type, true, out var ft) || !Enum.IsDefined(ft) || int.TryParse(type, out _)) return "Unknown event type: " + type;
            }
        if (r.ThresholdDelayedRtt is < 50 or > 1000) return "The online RTT limit must be 50-1000 ms.";
        if (r.ThresholdDelayedFrame is < 1 or > 30) return "The online delay limit must be 1-30 frames.";

        // [2026-12-17 server accounts] Each person has their own password now (Accounts page).
        if (!string.IsNullOrEmpty(r.NewPassword) || r.RemovePassword)
            return "Passwords belong to accounts now. Use the Accounts page to change one.";
        if (r.LoopbackIsOperator is not null)
            return "Everyone signs in with an account now, including on the PC running the server. This setting is retired.";
        return null;
    }

    public static string? FolderProblem(string folder)
    {
        try
        {
            var full = Path.GetFullPath(folder.Trim());
            if (!Path.IsPathRooted(folder.Trim())) return "Use the full folder path (for example D:\\EXVS2\\images).";
            if (!Directory.Exists(full)) return "That folder doesn't exist on the PC running the server.";
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return "That isn't a usable folder path.";
        }
    }

    // ---------- setup wizard ----------

    public OperatorSaveResponse SetupStep(OperatorSetupStepRequest r, bool isLoopback)
    {
        var step = (r.Step ?? "").Trim().ToLowerInvariant();
        if (step == "finish")
        {
            var fin = _store.Update(s => ServerJsonStore.Obj(s, "WebSetup")["Completed"] = true);
            if (!fin.Ok) return Fail("WriteFailed", fin.Error!);
            _live.WebSetup.Completed = true;
            var v = View(isLoopback);
            return new OperatorSaveResponse { Success = true, Status = "Ok", Messages = { "Setup finished. You can change everything later in Settings." }, RestartNeeded = v.RestartNeeded, Backup = fin.BackupName, Settings = v };
        }
        if (!Steps.Contains(step)) return Fail("Invalid", "Unknown setup step.");
        OperatorSaveResponse result;
        if (r.Skip)
        {
            var skipped = _store.Update(s => MarkStep(s, step));
            if (!skipped.Ok) return Fail("WriteFailed", skipped.Error!);
            result = new OperatorSaveResponse { Success = true, Status = "Skipped", Backup = skipped.BackupName };
        }
        else
        {
            // Only the fields that belong to this step.
            var only = new OperatorSettingsRequest();
            switch (step)
            {
                case "name": only.ServerName = r.ServerName ?? ""; only.RegionCode = r.RegionCode; break;
                case "matchmaking": only.MatchServerName = r.MatchServerName; only.MatchUrl = r.MatchUrl ?? (string.IsNullOrWhiteSpace(r.MatchServerName) ? "" : null); break;
                case "tagsecret":
                    if (string.IsNullOrEmpty(r.TagSecret)) return Fail("Invalid", "Paste the online tag secret, or skip this step.");
                    only.TagSecret = r.TagSecret; break;
                case "images":
                    if (string.IsNullOrWhiteSpace(r.ImagesFolder)) return Fail("Invalid", "Enter the images folder, or skip this step.");
                    only.ImagesFolder = r.ImagesFolder; break;
                case "games":
                    // Folders are saved as they're added (ui/operator/games/folders); this step just records it.
                    if (_live.GameFolders.Folders.Count == 0) return Fail("Invalid", "Add a game folder, or skip this step.");
                    break;
                case "connfilter":
                    if (r.ConnFilter is null) return Fail("Invalid", "Choose the connection filter settings, or skip this step.");
                    only.ConnFilter = r.ConnFilter; break;
                case "master":
                    // [2026-11-19] The master server panel saves itself (ui/operator/master); this step just records it.
                    break;
                case "keys":
                case "federation":
                case "card":
                case "lm":
                case "test":
                    // [2026-12-17 setup wizard] these steps save on their own panels (options, generate keys, LM hub); the step just records it.
                    if (step == "keys" && !string.IsNullOrEmpty(r.TagSecret)) only.TagSecret = r.TagSecret;
                    break;
            }
            result = Save(only, isLoopback, step);
            if (!result.Success) return result;
        }
        if (!_live.WebSetup.StepsDone.Contains(step)) _live.WebSetup.StepsDone.Add(step);
        result.Settings = View(isLoopback);
        result.RestartNeeded = result.Settings.RestartNeeded;
        return result;
    }

    private static void MarkStep(JsonObject s, string step)
    {
        var ws = ServerJsonStore.Obj(s, "WebSetup");
        var arr = ws["StepsDone"] as JsonArray ?? new JsonArray();
        if (!arr.Any(x => x?.GetValue<string>() == step)) arr.Add(step);
        ws["StepsDone"] = arr;
    }

    // ---------- server browser list ----------

    public OperatorSaveResponse Servers(OperatorServerListRequest r, bool isLoopback)
    {
        var op = (r.Op ?? "").Trim().ToLowerInvariant();
        var name = (r.Name ?? "").Trim();
        var list = _store.ReadConfig().LmBrowser.ServerBrowser.Servers ?? new();
        var existing = list.FindIndex(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        string? problem = op switch
        {
            "add" => NameProblem(name) ?? (existing >= 0 ? "A server with that name is already in the list." : null) ?? UrlProblem(r.Url),
            "update" => existing < 0 ? "That server isn't in the list."
                : r.NewName is { } nn && !string.Equals(nn.Trim(), name, StringComparison.OrdinalIgnoreCase) && list.Any(s => string.Equals(s.Name, nn.Trim(), StringComparison.OrdinalIgnoreCase)) ? "A server with that name is already in the list."
                : (r.NewName is not null ? NameProblem(r.NewName.Trim()) : null) ?? (r.Url is not null ? UrlProblem(r.Url) : null),
            "remove" => existing < 0 ? "That server isn't in the list." : null,
            _ => "Unknown operation.",
        };
        problem ??= op != "remove" && r.Region is not null ? RegionProblem(r.Region) : null;
        if (problem is not null) return Fail("Invalid", problem);

        var res = _store.Update(s =>
        {
            var sb = ServerJsonStore.Obj(ServerJsonStore.Obj(s, "LmBrowser"), "ServerBrowser");
            var arr = sb["Servers"] as JsonArray ?? new JsonArray();
            sb["Servers"] = arr;
            int Find() { for (var i = 0; i < arr.Count; i++) if (string.Equals(arr[i]?["Name"]?.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase)) return i; return -1; }
            switch (op)
            {
                case "add":
                    var added = new JsonObject { ["Name"] = name, ["Url"] = r.Url!.Trim() };
                    if (!string.IsNullOrWhiteSpace(r.Region)) added["Region"] = r.Region.Trim();
                    arr.Add(added);
                    break;
                case "update":
                    var o = (JsonObject)arr[Find()]!;
                    if (r.NewName is not null) o["Name"] = r.NewName.Trim();
                    if (r.Url is not null) o["Url"] = r.Url.Trim();
                    if (r.Region is not null) o["Region"] = r.Region.Trim();
                    break;
                case "remove": arr.RemoveAt(Find()); break;
            }
        });
        if (!res.Ok) return Fail("WriteFailed", res.Error!);
        // Live: the browser list is rebuilt from the saved list.
        _live.LmBrowser.ServerBrowser.Servers = res.Config!.LmBrowser.ServerBrowser.Servers ?? new();
        _browser?.Reload(_live.LmBrowser.ServerBrowser, _live.OnlineMatching.MatchUrl);
        var v = View(isLoopback);
        var msg = op switch { "add" => "Server added.", "remove" => "Server removed.", _ => "Server updated." };
        if (op != "add" && SameMatchmaker(list[existing].Url, v.MatchUrl) && op == "remove")
            msg += " It was this server's matchmaker; that setting is unchanged.";
        return new OperatorSaveResponse { Success = true, Status = "Ok", Messages = { msg }, Applied = { "Server browser list" }, RestartNeeded = v.RestartNeeded, Backup = res.BackupName, Settings = v };
    }

    private static string? NameProblem(string name) =>
        name.Length is < 1 or > 60 ? "Server names are 1-60 characters."
        : name.Any(char.IsControl) || name.IndexOfAny(new[] { '<', '>' }) >= 0 ? "Server names can't contain < > or control characters." : null;

    private static string? RegionProblem(string region) =>
        region.Trim().Length > 20 ? "A region is up to 20 characters (LA, NA, EU, JP, SEA, AU, LAN or your own)."
        : region.Any(char.IsControl) || region.IndexOfAny(new[] { '<', '>' }) >= 0 ? "A region can't contain < > or control characters." : null;

    private static string? UrlProblem(string? url) =>
        ServerBrowserService.StatusUri(url) is null ? "Enter the matchmaker address (http://host:28090, its /match URL or host:port)." : null;

    // ---------- images ----------

    public OperatorImagesResponse ScanImages(string? folder)
    {
        var f = string.IsNullOrWhiteSpace(folder) ? _live.WebSetup.ImagesFolder : folder;
        if (string.IsNullOrWhiteSpace(f)) return new() { Status = "NotSet", Message = "Set the images folder first." };
        var problem = FolderProblem(f);
        if (problem is not null) return new() { Status = "Invalid", Message = problem };
        var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png", ".webp", ".jpg", ".jpeg" };
        var root = Path.GetFullPath(f.Trim());
        var dirs = new[] { root }.Concat(SafeDirs(root)).ToList();
        var count = dirs.Sum(d => SafeFiles(d).Count(x => exts.Contains(Path.GetExtension(x))));
        return new() { Success = true, Status = "Ok", Images = count, Folders = dirs.Count, Message = $"{count} images in {dirs.Count} folder(s)." };
    }

    public async Task<OperatorImagesResponse> RunLabelerAsync(CancellationToken ct)
    {
        var f = _live.WebSetup.ImagesFolder;
        if (string.IsNullOrWhiteSpace(f)) return new() { Status = "NotSet", Message = "Set the images folder first." };
        var r = await _labeler.RunAsync(f, ct);
        return new() { Success = r.Ok, Status = r.Status, Message = r.Message, Images = r.Renamed };
    }

    private static IEnumerable<string> SafeDirs(string d) { try { return Directory.GetDirectories(d); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); } }
    private static IEnumerable<string> SafeFiles(string d) { try { return Directory.GetFiles(d); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); } }

    // ---------- helpers ----------

    /// <summary>
    /// 32 cryptographically random bytes, URL-safe base64 without padding (43 characters).
    /// Same encoding as per-card-server keys, without the <c>tk1.</c> prefix.
    /// </summary>
    public static string NewSharedSecret()
    {
        var raw = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>
    /// Operator-only: generate a new shared <see cref="OnlineTagConfigurations.TagSecret"/>, write it the same way
    /// as a pasted secret, apply it live, and return the value once. Refuses when the secret comes from the
    /// environment or this server is using a remote matchmaker (generate it there, then paste it here).
    /// The previous secret is not kept: <c>TagSecrets</c> is a per-matchmaker map, not a grace list.
    /// </summary>
    public OperatorGenerateTagSecretResponse GenerateTagSecret(bool isLoopback)
    {
        if (TagSecretFromEnvironment)
            return FailGenerate("FromEnvironment",
                $"The secret comes from the {TagSecretEnvVar} environment variable, which wins over server.json. Unset that variable before generating a new secret here.");
        var matchUrl = _store.ReadConfig().OnlineMatching.MatchUrl ?? "";
        if (!string.IsNullOrWhiteSpace(matchUrl))
            return FailGenerate("NotBuiltin",
                "Generate a new secret on the matchmaking server (this server is using a remote matchmaker), then paste it here.");

        var secret = NewSharedSecret();
        var saved = Save(new OperatorSettingsRequest { TagSecret = secret }, isLoopback);
        if (!saved.Success)
            return new OperatorGenerateTagSecretResponse
            {
                Success = false, Status = saved.Status, Messages = saved.Messages, Applied = saved.Applied,
                RestartNeeded = saved.RestartNeeded, Backup = saved.Backup, Settings = saved.Settings,
            };

        // The secret is returned once in this response only; it is never logged and never put in Settings.
        _log.LogInformation("Operator generated a new online tag secret; backup {Backup}", saved.Backup);
        return new OperatorGenerateTagSecretResponse
        {
            Success = true, Status = "Ok",
            Messages = { "A new online tag secret was generated. Copy or download it now; it is never shown again. The running server is using it now. Card servers that still use the old shared secret will be cut off until they are updated. Per-card-server keys are not affected." },
            Applied = saved.Applied, RestartNeeded = saved.RestartNeeded, Backup = saved.Backup,
            Settings = saved.Settings, TagSecret = secret,
        };
    }

    private static OperatorGenerateTagSecretResponse FailGenerate(string status, string message) =>
        new() { Success = false, Status = status, Messages = { message } };

    /// <summary>Push the saved active secret into the live config and outbound /tag clients. Never logs the value.</summary>
    private void ApplyLiveTagSecret(string secret, List<string> applied)
    {
        if ((_live.OnlineTag.TagSecret ?? "") == secret) return;
        _live.OnlineTag.TagSecret = secret;
        _outbound?.Apply(secret);
        applied.Add("Online tag secret");
    }

    private static OperatorSaveResponse Fail(string status, string message) => new() { Success = false, Status = status, Messages = { message } };

    /// <summary>host[:port] or URL → http(s)://host:port/match (port 28090 if none) and the host for StunHost (not for
    /// loopback, which cabs can't use).</summary>
    public static bool TryMatchUrl(string? input, out string? url, out string? stunHost, out string? error)
    {
        url = stunHost = error = null;
        var raw = (input ?? "").Trim();
        if (raw.Length == 0) { error = "Enter the matchmaker address."; return false; }
        if (!raw.Contains("://", StringComparison.Ordinal)) raw = "http://" + raw;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || string.IsNullOrEmpty(uri.Host) || raw.Any(char.IsWhiteSpace))
        {
            error = "That doesn't look like a matchmaker address (for example http://host:28090/match or host:28090).";
            return false;
        }
        var port = HasExplicitPort(raw) ? uri.Port : 28090;
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.Length == 0 || path.EndsWith("/status", StringComparison.OrdinalIgnoreCase)) path = "/match";
        var host = uri.Host;
        url = $"{uri.Scheme}://{(uri.HostNameType == UriHostNameType.IPv6 ? "[" + host.Trim('[', ']') + "]" : host)}:{port}{path}";
        var loop = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
        stunHost = loop ? null : host.Trim('[', ']');
        return true;
    }

    private static bool HasExplicitPort(string raw)
    {
        var afterScheme = raw[(raw.IndexOf("://", StringComparison.Ordinal) + 3)..];
        var hostPart = afterScheme.Split('/')[0];
        if (hostPart.StartsWith('[')) return hostPart.Contains("]:", StringComparison.Ordinal);
        return hostPart.Contains(':');
    }

    public static string? PortWarning(string url) =>
        url.Contains(":28080/", StringComparison.Ordinal) && !url.Contains("127.0.0.1", StringComparison.Ordinal) && !url.Contains("localhost", StringComparison.OrdinalIgnoreCase)
            ? "Port 28080 is a card server (and its web page). Public matchmakers use 28090." : null;

    public static bool SameMatchmaker(string? a, string? b)
    {
        var x = ServerBrowserService.StatusUri(a);
        var y = ServerBrowserService.StatusUri(b);
        return x is not null && y is not null && x.Port == y.Port && string.Equals(x.Host, y.Host, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>scheme://host:port of a matchmaker URL, or "builtin" when this server is the matchmaker.</summary>
    public static string OriginKeyOrBuiltin(string? matchUrl)
    {
        if (string.IsNullOrWhiteSpace(matchUrl)) return "builtin";
        if (TryMatchUrl(matchUrl, out var u, out _, out _) && ServerBrowserService.StatusUri(u) is { } a)
            return a.GetLeftPart(UriPartial.Authority);
        return ServerBrowserService.StatusUri(matchUrl)?.GetLeftPart(UriPartial.Authority) ?? "builtin";
    }

    /// <summary>Switch this card server to a listed server, or add an unlisted / "My servers" address and switch to it.
    /// The stored online tag secret for that matchmaker is applied automatically.</summary>
    public OperatorSaveResponse UseServer(OperatorUseServerRequest r, bool isLoopback)
    {
        var name = (r.Name ?? "").Trim();
        var url = (r.Url ?? "").Trim();
        var list = _store.ReadConfig().LmBrowser.ServerBrowser.Servers ?? new();
        var listed = list.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        if (listed is not null)
            return Save(new OperatorSettingsRequest { MatchServerName = listed.Name, TagSecret = r.TagSecret }, isLoopback);
        if (url.Length == 0)
            return Fail("Invalid", name.Length > 0
                ? "That server isn't in the server browser list. Send its address to use it."
                : "Pick a server.");
        if (UrlProblem(url) is { } err) return Fail("Invalid", err);
        if (name.Length > 0)
        {
            if (NameProblem(name) is { } np) return Fail("Invalid", np);
            if (r.Region is not null && RegionProblem(r.Region) is { } rp) return Fail("Invalid", rp);
            var add = Servers(new OperatorServerListRequest { Op = "add", Name = name, Url = url, Region = r.Region }, isLoopback);
            if (!add.Success) return add;
            var used = Save(new OperatorSettingsRequest { MatchServerName = name, TagSecret = r.TagSecret }, isLoopback);
            if (used.Success) used.Messages.Insert(0, "Added to the server list.");
            return used;
        }
        return Save(new OperatorSettingsRequest { MatchUrl = url, TagSecret = r.TagSecret }, isLoopback);
    }

    private static bool SecretSetFor(CardServerConfig f, string origin)
    {
        if (f.OnlineTag.TagSecrets?.Any(e => string.Equals(e.Origin, origin, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(e.Secret)) == true)
            return true;
        return string.Equals(OriginKeyOrBuiltin(f.OnlineMatching.MatchUrl), origin, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(f.OnlineTag.TagSecret);
    }

    private static List<string> SecretOrigins(CardServerConfig f)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in f.OnlineTag.TagSecrets ?? new())
            if (!string.IsNullOrEmpty(e.Secret) && !string.IsNullOrEmpty(e.Origin)) set.Add(e.Origin);
        if (!string.IsNullOrEmpty(f.OnlineTag.TagSecret)) set.Add(OriginKeyOrBuiltin(f.OnlineMatching.MatchUrl));
        return set.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string SecretOrigin(JsonObject s, OperatorSettingsRequest r, string? newMatchUrl)
    {
        if (!string.IsNullOrWhiteSpace(r.TagSecretServerName))
        {
            var arr = ServerJsonStore.Obj(ServerJsonStore.Obj(s, "LmBrowser"), "ServerBrowser")["Servers"] as JsonArray;
            if (arr is not null)
                foreach (var n in arr)
                    if (string.Equals(n?["Name"]?.GetValue<string>(), r.TagSecretServerName.Trim(), StringComparison.OrdinalIgnoreCase))
                        return OriginKeyOrBuiltin(n?["Url"]?.GetValue<string>());
        }
        if (!string.IsNullOrWhiteSpace(r.TagSecretUrl))
            return OriginKeyOrBuiltin(r.TagSecretUrl);
        var url = newMatchUrl ?? ServerJsonStore.Obj(s, "OnlineMatching")["MatchUrl"]?.GetValue<string>();
        return OriginKeyOrBuiltin(url);
    }

    private static bool SameOrigin(JsonObject s, string origin) =>
        string.Equals(OriginKeyOrBuiltin(ServerJsonStore.Obj(s, "OnlineMatching")["MatchUrl"]?.GetValue<string>()), origin, StringComparison.OrdinalIgnoreCase);

    private static JsonArray SecretsArr(JsonObject s)
    {
        var ot = ServerJsonStore.Obj(s, "OnlineTag");
        if (ot["TagSecrets"] is JsonArray a) return a;
        var n = new JsonArray();
        ot["TagSecrets"] = n;
        return n;
    }

    private static int FindSecret(JsonArray a, string origin)
    {
        for (var i = 0; i < a.Count; i++)
            if (string.Equals(a[i]?["Origin"]?.GetValue<string>(), origin, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    private static void SetMappedSecret(JsonObject s, string origin, string secret)
    {
        var a = SecretsArr(s);
        var i = FindSecret(a, origin);
        if (string.IsNullOrEmpty(secret))
        {
            if (i >= 0) a.RemoveAt(i);
            return;
        }
        if (i >= 0) ((JsonObject)a[i]!)["Secret"] = secret;
        else a.Add(new JsonObject { ["Origin"] = origin, ["Secret"] = secret });
    }

    private static string MappedSecret(JsonObject s, string origin)
    {
        if (ServerJsonStore.Obj(s, "OnlineTag")["TagSecrets"] is not JsonArray a) return "";
        var i = FindSecret(a, origin);
        return i < 0 ? "" : a[i]?["Secret"]?.GetValue<string>() ?? "";
    }

    private static string? CanonDay(string day) => Days.FirstOrDefault(d => string.Equals(d, day?.Trim(), StringComparison.OrdinalIgnoreCase));

    private static FesType FesOf(FesConfigurations f, string day) => day switch
    {
        "Monday" => f.MondayType, "Tuesday" => f.TuesdayType, "Wednesday" => f.WednesdayType, "Thursday" => f.ThursdayType,
        "Friday" => f.FridayType, "Saturday" => f.SaturdayType, _ => f.SundayType,
    };

    private static void SetFes(FesConfigurations f, string day, FesType t)
    {
        switch (day)
        {
            case "Monday": f.MondayType = t; break; case "Tuesday": f.TuesdayType = t; break; case "Wednesday": f.WednesdayType = t; break;
            case "Thursday": f.ThursdayType = t; break; case "Friday": f.FridayType = t; break; case "Saturday": f.SaturdayType = t; break;
            default: f.SundayType = t; break;
        }
    }
}
