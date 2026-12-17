using System.Net;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Controllers.UI;

/// <summary>
/// [exvs2-lobbies 2026-11-18] First-run setup and operator Settings (docs/WEBUI-LAUNCHER-PARITY.md).
/// The operator web UI needs a password session (header X-Operator-Session). Loopback alone does not open it.
/// GET ui/operator/status without a session returns only whether a password is set. There is no card-editing route here.
/// </summary>
[ApiController]
[Route("ui/operator")]
public class OperatorController : BaseController<OperatorController>
{
    private readonly OperatorAccess _access;
    private readonly OperatorSettingsService _svc;

    private readonly OperatorAuditLog? _audit;

    public OperatorController(OperatorAccess access, OperatorSettingsService svc, OperatorAuditLog? audit = null)
    {
        _access = access;
        _svc = svc;
        _audit = audit;
    }

    /// <summary>[2026-12-17 server accounts] Audit: which settings a save touched (secret values never written).</summary>
    private void Audit(string action, object request, bool ok)
    {
        if (_audit is null || !ok) return;
        var fields = request.GetType().GetProperties()
            .Select(p => (p.Name, V: p.GetValue(request)))
            .Where(x => x.V is not null && x.V is not false && !(x.V is string s && s.Length == 0) && x.Name != "Step" && x.Name != "Skip")
            .Select(x => ConfigOptions.IsSecretName(x.Name) || x.Name.Contains("Secret") ? x.Name + "=(secret)"
                : x.V is string or bool or int or uint or double ? $"{x.Name}={x.V}" : x.Name);
        _audit.Add(_access.Resolve(HttpContext)?.Username ?? "?", action, "", string.Join("; ", fields));
    }

    private IPAddress? Remote => HttpContext.Connection.RemoteIpAddress;
    private string? Session => Request.Headers[OperatorAccess.SessionHeader].FirstOrDefault();
    private bool IsOperator => _access.Can(HttpContext, OperatorPermissions.Settings);
    private bool IsLoopback => OperatorAccess.FromServerPc(Remote); // signed in already; only limits server-PC-only details

    private ObjectResult NotOperator() => StatusCode(403, new OperatorSaveResponse
    {
        Status = "NotOperator",
        Messages = { _access.DeniedMessage(HttpContext) },
    });

    [HttpGet("status")]
    public ActionResult<OperatorStatusResponse> Status()
    {
        // [#30] without a signed-in account the status reply says only whether sign-in is possible (plus the
        // first-admin flags the sign-in screen needs); no server name or version.
        var st = _svc.Status(Remote, Session);
        if (st.IsOperator) return st;
        return StatusCode(403, new OperatorStatusResponse
        {
            IsOperator = false, IsLoopback = st.IsLoopback, PasswordSet = st.PasswordSet,
            NeedsFirstAdmin = st.NeedsFirstAdmin, LegacyPasswordSet = st.LegacyPasswordSet, FromThisPc = st.FromThisPc,
        });
    }

    /// <summary>Create the first operator password from this PC. No other settings are returned. After this, sign in.</summary>
    [HttpPost("first-password")]
    public ActionResult<OperatorLoginResponse> FirstPassword([FromBody] OperatorLoginRequest r)
    {
        if (_access.PasswordSet)
            return StatusCode(403, new OperatorLoginResponse { Status = "PasswordSet", Message = "Sign in with the operator password." });
        if (!IsLoopback)
            return StatusCode(403, new OperatorLoginResponse { Status = "NotLoopback", Message = "Set the operator password on the PC running the server." });
        var save = _svc.Save(new OperatorSettingsRequest { NewPassword = r.Password }, true);
        if (!save.Success)
            return StatusCode(400, new OperatorLoginResponse { Status = save.Status, Message = string.Join(" ", save.Messages) });
        return new OperatorLoginResponse { Success = true, Status = "Ok", Message = "Password saved. Sign in to continue." };
    }

    [HttpPost("login")]
    public ActionResult<OperatorLoginResponse> Login([FromBody] OperatorLoginRequest r)
    {
        var res = _access.Login(Remote, r.Username, r.Password, out var session, out var pending);
        if (res == OperatorAccess.LoginResult.Ok) HttpContext.RequestServices?.GetService<ILogger<OperatorController>>()?.LogInformation("OPERATOR {User} signed in", r.Username.Trim());
        return res switch
        {
            OperatorAccess.LoginResult.Ok => new OperatorLoginResponse { Success = true, Status = "Ok", Session = session },
            OperatorAccess.LoginResult.NoAccounts => new OperatorLoginResponse { Status = "NoAccounts", Message = "There's no admin account yet. Open the Setup page to create it." },
            OperatorAccess.LoginResult.TooMany => new OperatorLoginResponse { Status = "TooMany", Message = "Too many wrong passwords. Wait a few minutes." },
            OperatorAccess.LoginResult.Busy => new OperatorLoginResponse { Status = "Busy", Message = "The server is busy. Try again in a moment." },
            OperatorAccess.LoginResult.NeedsCode => new OperatorLoginResponse { Status = "NeedsCode", Pending = pending, Message = "Enter the 6-digit code from your authenticator app." },
            _ => new OperatorLoginResponse { Status = "Wrong", Message = "That username or password isn't right." },
        };
    }

    [HttpPost("login-code")]
    public ActionResult<OperatorLoginResponse> LoginCode([FromBody] WebUIInfinite.Shared.Dto.Response.OperatorLoginCodeRequest r)
    {
        var res = _access.LoginCode(Remote, r.Pending, r.Code, out var session);
        return res switch
        {
            OperatorAccess.LoginResult.Ok => new OperatorLoginResponse { Success = true, Status = "Ok", Session = session },
            OperatorAccess.LoginResult.TooMany => new OperatorLoginResponse { Status = "TooMany", Message = "Too many wrong codes. Wait a few minutes." },
            _ => new OperatorLoginResponse { Status = "Wrong", Message = "That code isn't right or took too long. Sign in again." },
        };
    }

    [HttpPost("logout")]
    public ActionResult Logout() { _access.Logout(Session); return Ok(); }

    [HttpGet("settings")]
    public ActionResult<OperatorSettingsView> Settings() => IsOperator ? _svc.View(IsLoopback) : NotOperator();

    [HttpPost("settings")]
    public ActionResult<OperatorSaveResponse> Save([FromBody] OperatorSettingsRequest r)
    {
        if (!IsOperator) return NotOperator();
        // [2026-12-17 server accounts] Who counts as an operator is the admin's call.
        if (r.LoopbackIsOperator is not null && !_access.IsAdmin(HttpContext))
            return StatusCode(403, new OperatorSaveResponse { Status = "NotOperator", Messages = { "Only an admin can change access from this PC." } });
        var res = _svc.Save(r, IsLoopback);
        Audit("saved settings", r, res.Success);
        return res;
    }

    /// <summary>
    /// Generate a new shared OnlineTag.TagSecret, save it like a pasted secret, apply it live, and return the
    /// value once. Operator only. Never logs the secret.
    /// </summary>
    [HttpPost("tag-secret/generate")]
    public ActionResult<OperatorGenerateTagSecretResponse> GenerateTagSecret()
    {
        if (!IsOperator)
            return StatusCode(403, new OperatorGenerateTagSecretResponse
            {
                Status = "NotOperator",
                Messages = { _access.DeniedMessage(HttpContext) },
            });
        var gen = _svc.GenerateTagSecret(IsLoopback);
        _audit?.Add(_access.Resolve(HttpContext)?.Username ?? "?", "generated a new online tag secret");
        return gen;
    }

    [HttpPost("setup")]
    public ActionResult<OperatorSaveResponse> Setup([FromBody] OperatorSetupStepRequest r)
    {
        if (!IsOperator) return NotOperator();
        var res = _svc.SetupStep(r, IsLoopback);
        Audit("setup step " + r.Step + (r.Skip ? " (skipped)" : ""), r, res.Success);
        return res;
    }

    [HttpPost("servers")]
    public ActionResult<OperatorSaveResponse> Servers([FromBody] OperatorServerListRequest r) => IsOperator ? _svc.Servers(r, IsLoopback) : NotOperator();

    [HttpPost("use-server")]
    public ActionResult<OperatorSaveResponse> UseServer([FromBody] OperatorUseServerRequest r) => IsOperator ? _svc.UseServer(r, IsLoopback) : NotOperator();

    [HttpPost("images/scan")]
    public ActionResult<OperatorImagesResponse> Scan([FromBody] OperatorImagesRequest r) => IsOperator ? _svc.ScanImages(r.Folder) : NotOperator();

    [HttpPost("images/label")]
    public async Task<ActionResult<OperatorImagesResponse>> Label(CancellationToken ct) => IsOperator ? await _svc.RunLabelerAsync(ct) : NotOperator();
}
