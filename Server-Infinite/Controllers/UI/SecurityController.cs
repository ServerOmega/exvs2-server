using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Controllers.UI;

/// <summary>
/// [2026-12-17 security] ui/operator/security: own sessions and sign out everywhere, two-factor sign-in (admins),
/// the operator-page allowlist and Discord alerts (admins). docs/SERVER-ACCOUNTS.md.
/// </summary>
[ApiController]
[Route("ui/operator/security")]
public class SecurityController : ControllerBase
{
    private readonly OperatorAccess _access;
    private readonly OperatorAuditLog _audit;
    private readonly OperatorSecuritySettings _sec;
    private readonly CardServerConfig _cfg;

    public SecurityController(OperatorAccess access, OperatorAuditLog audit, OperatorSecuritySettings sec, IOptions<CardServerConfig> cfg)
    {
        _access = access; _audit = audit; _sec = sec; _cfg = cfg.Value;
    }

    private System.Net.IPAddress? Remote => HttpContext.Connection.RemoteIpAddress;
    private string? Session => Request.Headers[OperatorAccess.SessionHeader].FirstOrDefault();

    private OperatorPrincipal? Me(out ActionResult? denied)
    {
        var me = _access.Resolve(HttpContext);
        if (me?.AccountId is null) { denied = StatusCode(403, new ManageResult { Message = me is null ? _access.DeniedMessage(me) : "Sign in with your account." }); return null; }
        denied = null;
        Response.Headers.CacheControl = "no-store";
        return me;
    }

    [HttpGet]
    public ActionResult<SecurityView> Get()
    {
        if (Me(out var d) is not { } me) return d!;
        var a = _access.Accounts.ById(me.AccountId);
        var s = _sec.Get();
        var v = new SecurityView
        {
            IsAdmin = me.IsAdmin, Username = me.Username, TotpEnabled = a?.TotpEnabled == true, RecoveryCodesLeft = a?.RecoveryHashes.Count ?? 0,
            Sessions = _access.Sessions(me.IsAdmin ? null : me.AccountId, Session, me.Can(OperatorPermissions.PlayerIps) || me.IsAdmin).Select(x => new SessionDto
            {
                Id = x.Id, Username = x.Username, Role = x.Role, CreatedUtc = x.CreatedUtc, LastSeenUtc = x.LastSeenUtc, UntilUtc = x.UntilUtc, Ip = x.Ip, Current = x.Current,
            }).ToList(),
            Https = Request.IsHttps,
        };
        if (me.IsAdmin)
        {
            v.OperatorAllowlist = s.OperatorAllowlist; v.DiscordWebhookSet = s.DiscordWebhook.Length > 0;
            v.AlertUpdateAvailable = s.AlertUpdateAvailable; v.AlertErrorSpike = s.AlertErrorSpike; v.AlertPeerDropped = s.AlertPeerDropped;
            v.AlertRestart = s.AlertRestart; v.ErrorSpikeThreshold = s.ErrorSpikeThreshold;
        }
        return v;
    }

    [HttpPost("sessions/end")]
    public ActionResult<ManageResult> EndSession([FromBody] CodeRequest r)
    {
        if (Me(out var d) is not { } me) return d!;
        var ok = _access.EndSession(r.Id ?? "", me.IsAdmin ? null : me.AccountId);
        if (ok) _audit.Add(me.Username, "signed out a session", r.Id ?? "");
        return ok ? new ManageResult { Success = true, Message = "Signed out." } : BadRequest(new ManageResult { Message = "That session is already gone." });
    }

    [HttpPost("sessions/end-all")]
    public ActionResult<ManageResult> EndAll([FromQuery] string? username)
    {
        if (Me(out var d) is not { } me) return d!;
        string? target = me.AccountId;
        if (!string.IsNullOrWhiteSpace(username) && me.IsAdmin) target = _access.Accounts.ByUsername(username)?.Id;
        if (target is null) return BadRequest(new ManageResult { Message = "That account doesn't exist." });
        var n = _access.EndSessionsOf(target, target == me.AccountId ? Session : null);
        _audit.Add(me.Username, "signed out everywhere", _access.Accounts.ById(target)?.Username ?? "", n + " session(s)");
        return new ManageResult { Success = true, Message = $"Signed out {n} other session(s)." };
    }

    [HttpPost("totp/begin")]
    public ActionResult<TotpSetupResponse> TotpBegin()
    {
        if (Me(out var d) is not { } me) return d!;
        if (!me.IsAdmin) return StatusCode(403, new TotpSetupResponse { Message = "Two-factor sign-in is for admins." });
        var a = _access.Accounts.ById(me.AccountId)!;
        if (a.TotpEnabled) return BadRequest(new TotpSetupResponse { Message = "Two-factor sign-in is already on." });
        var (secret, uri) = _access.BeginTotpSetup(a);
        return new TotpSetupResponse { Success = true, Secret = secret, Uri = uri };
    }

    [HttpPost("totp/confirm")]
    public ActionResult<TotpSetupResponse> TotpConfirm([FromBody] CodeRequest r)
    {
        if (Me(out var d) is not { } me) return d!;
        if (!me.IsAdmin) return StatusCode(403, new TotpSetupResponse { Message = "Two-factor sign-in is for admins." });
        var (ok, err, recovery) = _access.ConfirmTotpSetup(_access.Accounts.ById(me.AccountId)!, r.Code);
        if (!ok) return BadRequest(new TotpSetupResponse { Message = err ?? "Couldn't turn it on." });
        _audit.Add(me.Username, "turned on two-factor sign-in");
        return new TotpSetupResponse { Success = true, RecoveryCodes = recovery, Message = "Two-factor sign-in is on. Save these recovery codes now; they won't be shown again." };
    }

    [HttpPost("totp/disable")]
    public ActionResult<ManageResult> TotpDisable([FromBody] CodeRequest r)
    {
        if (Me(out var d) is not { } me) return d!;
        var target = me.AccountId!;
        if (!string.IsNullOrWhiteSpace(r.Id) && me.IsAdmin) target = r.Id!; // admin turns it off for someone who lost their phone
        var a = _access.Accounts.ById(target);
        if (a is null) return BadRequest(new ManageResult { Message = "That account doesn't exist." });
        if (target == me.AccountId && !_access.VerifyPassword(a, r.Password, Remote)) return BadRequest(new ManageResult { Message = "Your password isn't right." });
        if (target != me.AccountId && !me.IsAdmin) return StatusCode(403, new ManageResult { Message = "Only an admin can do this." });
        var res = _access.DisableTotp(target);
        if (res.Ok) _audit.Add(me.Username, "turned off two-factor sign-in", a.Username);
        return res.Ok ? new ManageResult { Success = true, Message = "Two-factor sign-in is off." } : BadRequest(new ManageResult { Message = res.Error ?? "" });
    }

    [HttpPost("settings")]
    public ActionResult<ManageResult> SaveSettings([FromBody] SecuritySettingsRequest r)
    {
        if (Me(out var d) is not { } me) return d!;
        if (!me.IsAdmin) return StatusCode(403, new ManageResult { Message = "Only an admin can change security settings." });
        var before = _sec.Get();
        var s = new SecuritySettings
        {
            OperatorAllowlist = r.OperatorAllowlist ?? before.OperatorAllowlist,
            DiscordWebhook = r.DiscordWebhook is null ? "(keep)" : r.DiscordWebhook.Trim(),
            AlertUpdateAvailable = r.AlertUpdateAvailable, AlertErrorSpike = r.AlertErrorSpike, AlertPeerDropped = r.AlertPeerDropped,
            AlertRestart = r.AlertRestart, ErrorSpikeThreshold = r.ErrorSpikeThreshold,
        };
        var problem = _sec.Save(s, Remote);
        if (problem is not null) return BadRequest(new ManageResult { Message = problem });
        var after = _sec.Get();
        _audit.Add(me.Username, "changed security settings", "",
            $"allowlist {before.OperatorAllowlist.Count} -> {after.OperatorAllowlist.Count} entr(ies); Discord alerts {(after.DiscordWebhook.Length > 0 ? "on" : "off")}");
        return new ManageResult { Success = true, Message = "Saved." };
    }

    [HttpPost("alerts/test")]
    public async Task<ActionResult<ManageResult>> TestAlert([FromServices] DiscordAlerts alerts)
    {
        if (Me(out var d) is not { } me) return d!;
        if (!me.IsAdmin) return StatusCode(403, new ManageResult { Message = "Only an admin can do this." });
        var ok = await alerts.SendAsync("Test alert from " + (_cfg.ServerName.Length > 0 ? _cfg.ServerName : "your EXVS2 server") + ". Alerts are working.");
        _audit.Add(me.Username, "sent test alert", "", ok ? "ok" : "failed");
        return ok ? new ManageResult { Success = true, Message = "Sent. Check your Discord channel." } : BadRequest(new ManageResult { Message = "Couldn't send. Check the webhook URL." });
    }
}
