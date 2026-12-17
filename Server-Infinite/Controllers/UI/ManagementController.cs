using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Controllers.UI;

/// <summary>
/// [2026-12-17 management] Dashboard, maintenance, logs, updates, backups and security. Every action checks its
/// permission on the server and is audited. docs/SERVER-ACCOUNTS.md.
/// </summary>
[ApiController]
[Route("ui/operator")]
public class ManagementController : ControllerBase
{
    private readonly OperatorAccess _access;
    private readonly OperatorAuditLog _audit;
    public ManagementController(OperatorAccess access, OperatorAuditLog audit) { _access = access; _audit = audit; }

    private IPAddressRemote Remote => new(HttpContext.Connection.RemoteIpAddress);
    private readonly record struct IPAddressRemote(System.Net.IPAddress? Ip);
    private string? Session => Request.Headers[OperatorAccess.SessionHeader].FirstOrDefault();

    private OperatorPrincipal? Need(string perm, out ActionResult? denied)
    {
        var me = _access.Resolve(HttpContext);
        if (me is null || !me.Can(perm)) { denied = StatusCode(403, new ManageResult { Message = _access.DeniedMessage(me) }); return null; }
        denied = null;
        Response.Headers.CacheControl = "no-store";
        return me;
    }

    /// <summary>Backups: admins, or operators given the backups permission.</summary>
    private OperatorPrincipal? NeedBackups(out ActionResult? denied)
    {
        var me = _access.Resolve(HttpContext);
        if (me is null || !(me.IsAdmin || me.Can(OperatorPermissions.Backups))) { denied = StatusCode(403, new ManageResult { Message = _access.DeniedMessage(me) }); return null; }
        denied = null;
        return me;
    }

    private OperatorPrincipal? NeedAdmin(out ActionResult? denied)
    {
        var me = _access.Resolve(HttpContext);
        if (me?.IsAdmin != true) { denied = StatusCode(403, new ManageResult { Message = me is null ? _access.DeniedMessage(me) : "Only an admin can do this." }); return null; }
        denied = null;
        Response.Headers.CacheControl = "no-store";
        return me;
    }

    // ---- dashboard ----
    [HttpGet("dashboard")]
    public ActionResult<DashboardView> Dashboard([FromServices] DashboardService dash)
    {
        if (Need(OperatorPermissions.Dashboard, out var d) is not { } me) return d!;
        var v = dash.Get(me.Can(OperatorPermissions.PlayerIps));
        return v;
    }

    // ---- maintenance ----
    private static MaintenanceViewDto ToDto(MaintenanceView v, bool canRestart) => new()
    {
        Draining = v.Draining, DrainReason = v.DrainReason, DrainSinceUtc = v.DrainSinceUtc, InMatch = v.InMatch, Searching = v.Searching,
        RestartWhenDrained = v.RestartWhenDrained, NextRestartLocal = v.NextRestartLocal, CanRestart = canRestart,
        Settings = new MaintenanceSettingsDto { RestartTimes = v.Settings.RestartTimes, Days = v.Settings.Days, DrainMinutes = v.Settings.DrainMinutes,
            MaxDrainMinutes = v.Settings.MaxDrainMinutes, Message = v.Settings.Message },
    };

    [HttpGet("maintenance")]
    public ActionResult<MaintenanceViewDto> Maintenance([FromServices] MaintenanceService m)
    {
        if (Need(OperatorPermissions.Maintenance, out var d) is not { } me) return d!;
        return ToDto(m.View(), me.Can(OperatorPermissions.Restart));
    }

    [HttpPost("maintenance/action")]
    public ActionResult<MaintenanceViewDto> MaintenanceAction([FromServices] MaintenanceService m, [FromBody] MaintenanceActionRequest r)
    {
        if (Need(OperatorPermissions.Maintenance, out var d) is not { } me) return d!;
        switch ((r.Action ?? "").Trim().ToLowerInvariant())
        {
            case "drain": m.StartDrain(me.Username, "manual", false); break;
            case "stop-drain": m.StopDrain(me.Username); break;
            case "restart":
            case "restart-drained":
                if (!me.Can(OperatorPermissions.Restart)) return StatusCode(403, new ManageResult { Message = "Your account can't restart the server." });
                m.RestartNow(me.Username, r.Action!.StartsWith("restart-drained"), r.MaxDrainMinutes);
                break;
            default: return BadRequest(new ManageResult { Message = "Unknown action." });
        }
        return ToDto(m.View(), me.Can(OperatorPermissions.Restart));
    }

    [HttpPost("maintenance/schedule")]
    public ActionResult<ManageResult> Schedule([FromServices] MaintenanceService m, [FromBody] MaintenanceSettingsDto s)
    {
        if (Need(OperatorPermissions.Maintenance, out var d) is not { } me) return d!;
        if (!me.Can(OperatorPermissions.Restart)) return StatusCode(403, new ManageResult { Message = "Your account can't schedule restarts." });
        var problem = m.SaveSettings(me.Username, new MaintenanceSettings { RestartTimes = s.RestartTimes, Days = s.Days, DrainMinutes = s.DrainMinutes, MaxDrainMinutes = s.MaxDrainMinutes, Message = s.Message });
        return problem is null ? new ManageResult { Success = true, Message = "Saved." } : BadRequest(new ManageResult { Message = problem });
    }

    // ---- logs ----
    [HttpGet("logs")]
    public ActionResult<LogsView> Logs([FromServices] LogManager logs, [FromQuery] string? file, [FromQuery] string? search, [FromQuery] bool errors = false, [FromQuery] int max = 300)
    {
        if (Need(OperatorPermissions.Logs, out var d) is not { } me) return d!;
        var ips = me.Can(OperatorPermissions.PlayerIps);
        return new LogsView
        {
            SeesIps = ips,
            Files = logs.Files().Take(40).Select(f => new LogFileDto { Name = f.Name, Bytes = f.Bytes, ModifiedUtc = f.ModifiedUtc }).ToList(),
            Lines = logs.Tail(file, search, errors, max, ips).Select(l => new LogLineDto { File = l.File, Text = l.Text, Error = l.Error }).ToList(),
        };
    }

    [HttpGet("logs/bundle")]
    public IActionResult Bundle([FromServices] LogManager logs, [FromQuery] int days = 3)
    {
        if (Need(OperatorPermissions.Logs, out var d) is not { } me) return d!;
        var ips = me.Can(OperatorPermissions.PlayerIps);
        var bytes = logs.Bundle(days, ips, out var n);
        _audit.Add(me.Username, "downloaded log bundle", "", $"{n} file(s), {days} day(s), IPs {(ips ? "shown" : "masked")}");
        return File(bytes, "application/zip", $"server-logs-{DateTime.UtcNow:yyyyMMdd-HHmm}.zip");
    }

    // ---- updates ----
    [HttpGet("updates")]
    public ActionResult<UpdateStatusDto> Updates([FromServices] UpdateStatusService u)
    {
        if (Need(OperatorPermissions.Updates, out var d) is null) return d!;
        var s = u.Get();
        var dto = new UpdateStatusDto
        {
            RunningVersion = s.RunningVersion, AutoUpdateEnabled = s.AutoUpdateEnabled, Channel = s.Channel, LastCheckUtc = s.LastCheckUtc,
            StagedVersion = s.StagedVersion, StagedAtUtc = s.StagedAtUtc, Failed = s.Failed, History = s.History, PreviousAvailable = s.PreviousAvailable,
        };
        FillWeb(dto, u);
        return dto;
    }

    private static void FillWeb(UpdateStatusDto dto, UpdateStatusService u)
    {
        var w = u.WebState();
        dto.HelperInstalled = w.HelperInstalled; dto.RequestPending = w.RequestPending; dto.LastAction = w.LastAction;
        dto.LastOk = w.LastOk; dto.LastMessage = w.LastMessage; dto.LastFinishedUtc = w.LastFinishedUtc;
        dto.CanInstall = w.HelperInstalled && !w.RequestPending;
    }

    /// <summary>One-click check / install / rollback. Admin only. The request is picked up by the root helper, which only
    /// installs releases that were verified against the built-in release keys.</summary>
    [HttpPost("updates/action")]
    public ActionResult<ManageResult> UpdateAction([FromServices] UpdateStatusService u, [FromBody] UpdateActionRequest r)
    {
        if (NeedAdmin(out var d) is not { } me) return d!;
        var res = u.RequestWebAction(r.Action ?? "", me.Username);
        if (res.Success) _audit.Add(me.Username, "requested update " + (r.Action ?? ""), "", "");
        return res.Success ? res : BadRequest(res);
    }

    // ---- backups ----
    [HttpGet("backups")]
    public ActionResult<ConfigBackupsView> Backups([FromServices] ConfigBackupService b)
    {
        if (NeedBackups(out var d) is null) return d!;
        return new ConfigBackupsView { History = b.History().Select(h => new ConfigHistoryDto { Id = h.Id, Utc = h.Utc, Bytes = h.Bytes, Summary = h.Summary }).ToList() };
    }

    [HttpGet("backups/download")]
    public IActionResult Download([FromServices] ConfigBackupService b)
    {
        if (NeedBackups(out var d) is not { } me) return d!;
        _audit.Add(me.Username, "downloaded settings backup");
        return File(b.Download(), "application/json", $"server-{DateTime.UtcNow:yyyyMMdd-HHmm}.json");
    }

    [HttpPost("backups/restore")]
    public ActionResult<ManageResult> Restore([FromServices] ConfigBackupService b, [FromBody] ConfigRestoreRequest r)
    {
        if (NeedBackups(out var d) is not { } me) return d!;
        var res = !string.IsNullOrWhiteSpace(r.Id) ? b.Revert(me.Username, r.Id!) : b.Restore(me.Username, r.Text ?? "");
        return res.Success ? new ManageResult { Success = true, Message = res.Message } : BadRequest(new ManageResult { Message = res.Message });
    }

    // ---- federation overview ----
    [HttpGet("federation")]
    public ActionResult<FederationOverview> Federation([FromServices] ConfigOptionsService options)
    {
        if (Need(OperatorPermissions.Federation, out var d) is not { } me) return d!;
        var v = new FederationOverview();
        var node = HttpContext.RequestServices.GetService<ServerInfinite.Federation.FederationNode>();
        try
        {
            if (node?.StatusJson() is { } st)
            {
                v.Enabled = st["enabled"]?.GetValue<bool>() ?? false;
                v.ServerId = st["serverId"]?.ToString() ?? "";
                if (st["peers"] is JsonArray peers)
                    foreach (var p in peers.OfType<JsonObject>())
                    {
                        var up = p["up"]?.GetValue<bool>() ?? p["reachable"]?.GetValue<bool>() ?? false;
                        v.Peers.Add(new FederationPeerDto { Name = p["name"]?.ToString() ?? p["serverId"]?.ToString() ?? "?", State = up ? "Connected" : "Not connected",
                            Detail = p["heardFrom"] is { } h ? "last heard " + h : "" });
                    }
            }
        }
        catch (Exception) { }
        if (ConfigOptionsService.CanView(me))
        {
            var all = options.View(me);
            v.Sections = all.Sections.Where(s => s.Name.StartsWith("Federation", StringComparison.OrdinalIgnoreCase) || s.Name.StartsWith("Friends", StringComparison.OrdinalIgnoreCase)).ToList();
        }
        return v;
    }
    
    // ---- federated server manager and key manager ----
    [HttpGet("federation/peers")]
    public ActionResult<FederationOverview> FederationPeers([FromServices] FederationPeersService fp, [FromServices] ConfigOptionsService options,
        [FromServices] Microsoft.Extensions.Options.IOptions<ServerInfinite.Models.Config.CardServerConfig> cfg,
        [FromServices] Microsoft.AspNetCore.Hosting.IWebHostEnvironment env)
    {
        var ov = (Federation(options).Result as OkObjectResult)?.Value as FederationOverview ?? Federation(options).Value ?? new FederationOverview();
        if (Need(OperatorPermissions.Federation, out var d) is not { } me) return d!;
        var node = HttpContext.RequestServices.GetService<ServerInfinite.Federation.FederationNode>();
        var live = new Dictionary<string, (string State, bool Auto)>();
        try
        {
            if (node?.StatusJson() is { } st)
            {
                ov.OwnServerId = st["serverId"]?.ToString() ?? "";
                if (st["peers"] is JsonArray peers)
                    foreach (var p in peers.OfType<JsonObject>())
                    {
                        var id = p["serverId"]?.ToString() ?? "";
                        var up = p["up"]?.GetValue<bool>() ?? false;
                        live[id] = (up ? "Connected" : "Not connected", p["auto"]?.GetValue<bool>() ?? false);
                    }
            }
        }
        catch (Exception) { }
        var info = fp.Info();
        ov.Enabled = info.FederationEnabled;
        ov.MasterListPeers = info.MasterListPeers;
        ov.CanManagePeers = me.IsAdmin;
        var saved = fp.List();
        foreach (var p in saved)
            ov.Configured.Add(new FederationConfiguredPeerDto { ServerId = p.ServerId, Name = p.Name, Url = me.IsAdmin ? p.Url : "", Enabled = p.Enabled,
                State = !p.Enabled ? "Off" : live.TryGetValue(p.ServerId, out var l) ? l.State : "Not connected" });
        foreach (var (id, l) in live.Where(kv => kv.Value.Auto && saved.All(s => s.ServerId != kv.Key)))
            ov.Configured.Add(new FederationConfiguredPeerDto { ServerId = id, Auto = true, Enabled = true, State = l.State });
        try
        {
            var kf = Path.IsPathRooted(info.IdentityKeyFile) ? info.IdentityKeyFile : Path.Combine(env.ContentRootPath, info.IdentityKeyFile);
            ov.IdentityKeyPresent = System.IO.File.Exists(kf);
            if (ov.IdentityKeyPresent) ov.IdentityKeyCreatedUtc = System.IO.File.GetCreationTimeUtc(kf);
        }
        catch (Exception) { }
        return ov;
    }

    [HttpPost("federation/peers")]
    public ActionResult<ManageResult> ChangePeer([FromServices] FederationPeersService fp, [FromBody] FederationPeerChangeRequest r)
    {
        if (NeedAdmin(out var d) is not { } me) return d!;
        var own = HttpContext.RequestServices.GetService<ServerInfinite.Federation.FederationNode>()?.SelfId;
        var res = fp.Change(me.Username, r.Action ?? "", r.ServerId ?? "", r.Name ?? "", r.Url ?? "", own);
        return res.Ok ? new ManageResult { Success = true, Message = res.Message } : BadRequest(new ManageResult { Message = res.Message });
    }
}
