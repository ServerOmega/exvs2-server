using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Controllers.UI;

/// <summary>
/// [2026-12-17 server accounts] Server management accounts (docs/SERVER-ACCOUNTS.md).
/// POST first-admin: first-time setup (setup code from the console, or the old operator password on an upgraded server).
/// GET/POST below: admins only (list, create, change role/permissions, disable, reset password, delete); the server
/// refuses anything that would leave no admin who can sign in. POST me/password: any signed-in account changes its own
/// password. Passwords and hashes are never returned or logged.
/// </summary>
[ApiController]
[Route("ui/operator/accounts")]
public class OperatorAccountsController : ControllerBase
{
    private readonly OperatorAccess _access;
    private readonly OperatorSettingsService? _svc;
    private readonly ILogger<OperatorAccountsController>? _log;
    private readonly OperatorAuditLog? _audit;

    public OperatorAccountsController(OperatorAccess access, OperatorSettingsService? svc = null, ILogger<OperatorAccountsController>? log = null,
        OperatorAuditLog? audit = null)
    {
        _access = access;
        _svc = svc;
        _log = log;
        _audit = audit;
    }

    private IPAddress? Remote => HttpContext.Connection.RemoteIpAddress;
    private OperatorPrincipal? Me => _access.Resolve(HttpContext);
    private string? Session => Request.Headers[OperatorAccess.SessionHeader].FirstOrDefault();

    private ObjectResult Refused(string message, int code = 403) =>
        StatusCode(code, new OperatorAccountsResponse { Status = code == 403 ? "NotAllowed" : "Bad", Message = message });

    [HttpPost("first-admin")]
    public ActionResult<OperatorLoginResponse> FirstAdmin([FromBody] OperatorFirstAdminRequest r)
    {
        var legacy = _access.LegacyPasswordSet;
        var res = _access.CreateFirstAdmin(Remote, r.SetupCode, r.LegacyPassword, r.Username, r.Password, out var session, out var error);
        if (res != OperatorAccess.FirstAdminResult.Ok)
            return new OperatorLoginResponse { Status = res.ToString(), Message = error };
        _log?.LogInformation("OPERATOR first admin account {User} created ({How})", r.Username.Trim(), legacy && string.IsNullOrWhiteSpace(r.SetupCode) ? "old operator password" : "setup code");
        _audit?.Add(r.Username.Trim(), "created first admin", r.Username.Trim(), legacy && string.IsNullOrWhiteSpace(r.SetupCode) ? "with the old operator password (now retired)" : "with the setup code");
        if (legacy) _svc?.RetireLegacyPassword();
        return new OperatorLoginResponse { Success = true, Status = "Ok", Session = session };
    }

    [HttpGet]
    public ActionResult<OperatorAccountsResponse> List()
    {
        var me = Me;
        if (me?.IsAdmin != true) return Refused(_access.DeniedMessage(me));
        Response.Headers.CacheControl = "no-store";
        return View(me);
    }

    [HttpPost]
    public ActionResult<OperatorAccountsResponse> Create([FromBody] OperatorAccountCreateRequest r)
    {
        var me = Me;
        if (me?.IsAdmin != true) return Refused(_access.DeniedMessage(me));
        var res = _access.Accounts.Create(r.Username, r.Password, (r.Role ?? "").Trim().ToLowerInvariant(), r.Permissions);
        if (!res.Ok) return Refused(res.Error!, 400);
        _log?.LogInformation("OPERATOR {By} created {Role} account {User}", me.Username, res.Account!.Role, res.Account.Username);
        _audit?.Add(me.Username, "created account", res.Account.Username, $"role {res.Account.Role}; permissions: {string.Join(", ", res.Account.Permissions)}");
        return View(me, "Account created.");
    }

    [HttpPost("{id}/update")]
    public ActionResult<OperatorAccountsResponse> Update(string id, [FromBody] OperatorAccountUpdateRequest r)
    {
        var me = Me;
        if (me?.IsAdmin != true) return Refused(_access.DeniedMessage(me));
        if (id == me.AccountId && (r.Role is not null || r.Disabled is not null))
            return Refused("You can't change your own role or turn off your own account. Another admin can.", 400);
        var before = _access.Accounts.ById(id)?.Clone();
        var res = _access.Accounts.Update(id, r.Role?.Trim().ToLowerInvariant(), r.Permissions, r.Disabled);
        if (!res.Ok) return Refused(res.Error!, 400);
        _audit?.Add(me.Username, "changed account", res.Account!.Username,
            $"role {before?.Role}->{res.Account.Role}; permissions [{string.Join(", ", before?.Permissions ?? new())}]->[{string.Join(", ", res.Account.Permissions)}]; {(before?.Disabled == true ? "off" : "on")}->{(res.Account.Disabled ? "off" : "on")}");
        _log?.LogInformation("OPERATOR {By} changed account {User}: role {Role}, {Count} permissions, {State}", me.Username,
            res.Account!.Username, res.Account.Role, res.Account.Permissions.Count, res.Account.Disabled ? "turned off" : "on");
        return View(me, "Saved.");
    }

    [HttpPost("{id}/password")]
    public ActionResult<OperatorAccountsResponse> ResetPassword(string id, [FromBody] OperatorAccountPasswordRequest r)
    {
        var me = Me;
        if (me?.IsAdmin != true) return Refused(_access.DeniedMessage(me));
        if (id == me.AccountId) return Refused("Use \"Change my password\" for your own account.", 400);
        var res = _access.Accounts.SetPassword(id, r.Password);
        if (!res.Ok) return Refused(res.Error!, 400);
        _log?.LogInformation("OPERATOR {By} reset the password of {User}", me.Username, res.Account!.Username);
        _audit?.Add(me.Username, "reset password", res.Account.Username);
        return View(me, "Password changed. That person's open sign-ins ended.");
    }

    [HttpPost("{id}/delete")]
    public ActionResult<OperatorAccountsResponse> Delete(string id)
    {
        var me = Me;
        if (me?.IsAdmin != true) return Refused(_access.DeniedMessage(me));
        if (id == me.AccountId) return Refused("You can't delete your own account. Another admin can.", 400);
        var res = _access.Accounts.Delete(id);
        if (!res.Ok) return Refused(res.Error!, 400);
        _log?.LogInformation("OPERATOR {By} deleted account {User}", me.Username, res.Account!.Username);
        _audit?.Add(me.Username, "deleted account", res.Account.Username);
        return View(me, "Account deleted.");
    }

    /// <summary>Change your own password (needs the current one). Your other sign-ins end; this one gets a new session.</summary>
    [HttpPost("me/password")]
    public ActionResult<OperatorAccountsResponse> ChangeMine([FromBody] OperatorAccountPasswordRequest r)
    {
        var me = Me;
        var acct = me?.AccountId is { } aid ? _access.Accounts.ById(aid) : null;
        if (acct is null) return Refused(me is null ? _access.DeniedMessage(me) : "Sign in with your account to change its password.");
        if (!_access.VerifyPassword(acct, r.CurrentPassword, Remote)) return Refused("Your current password isn't right.", 400);
        var res = _access.Accounts.SetPassword(acct.Id, r.Password);
        if (!res.Ok) return Refused(res.Error!, 400);
        _access.Logout(Session);
        var session = _access.NewSession(res.Account!);
        _log?.LogInformation("OPERATOR {User} changed their password", acct.Username);
        _audit?.Add(acct.Username, "changed own password");
        return new OperatorAccountsResponse { Success = true, Status = "Ok", Message = "Password changed.", Session = session };
    }

    private OperatorAccountsResponse View(OperatorPrincipal me, string? message = null) => new()
    {
        Success = true,
        Status = "Ok",
        Message = message,
        AllPermissions = OperatorPermissions.All.ToList(),
        Accounts = _access.Accounts.List().Select(a => new OperatorAccountRow
        {
            Id = a.Id,
            Username = a.Username,
            Role = a.Role,
            Permissions = a.IsAdmin ? OperatorPermissions.All.ToList() : a.Permissions,
            Disabled = a.Disabled,
            Created = a.CreatedUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC",
            LastSignIn = a.LastSignInUtc is { } t ? t.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC" : "",
            IsYou = a.Id == me.AccountId,
        }).ToList(),
    };
}
