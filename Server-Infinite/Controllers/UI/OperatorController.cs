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

    public OperatorController(OperatorAccess access, OperatorSettingsService svc)
    {
        _access = access;
        _svc = svc;
    }

    private IPAddress? Remote => HttpContext.Connection.RemoteIpAddress;
    private string? Session => Request.Headers[OperatorAccess.SessionHeader].FirstOrDefault();
    private bool IsOperator => _access.HasSession(Session);
    private bool IsLoopback => _access.IsLoopbackOperator(Remote);

    private ObjectResult NotOperator() => StatusCode(403, new OperatorSaveResponse
    {
        Status = "NotOperator",
        Messages = { _access.PasswordSet ? "Sign in with the operator password." : "Open this page on the PC running the server (http://localhost)." },
    });

    [HttpGet("status")]
    public ActionResult<OperatorStatusResponse> Status()
    {
        if (!IsOperator)
            return StatusCode(403, new OperatorStatusResponse
            {
                IsOperator = false,
                IsLoopback = IsLoopback,
                PasswordSet = _access.PasswordSet,
            });
        var full = _svc.Status(Remote, Session);
        full.IsOperator = true;
        return full;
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
        var res = _access.Login(Remote, r.Password, out var session);
        return res switch
        {
            OperatorAccess.LoginResult.Ok => new OperatorLoginResponse { Success = true, Status = "Ok", Session = session },
            OperatorAccess.LoginResult.NoPassword => new OperatorLoginResponse { Status = "NoPassword", Message = "No operator password is set. Open this page on the PC running the server." },
            OperatorAccess.LoginResult.TooMany => new OperatorLoginResponse { Status = "TooMany", Message = "Too many wrong passwords. Wait a minute." },
            _ => new OperatorLoginResponse { Status = "Wrong", Message = "That password isn't right." },
        };
    }

    [HttpPost("logout")]
    public ActionResult Logout() { _access.Logout(Session); return Ok(); }

    [HttpGet("settings")]
    public ActionResult<OperatorSettingsView> Settings() => IsOperator ? _svc.View(IsLoopback) : NotOperator();

    [HttpPost("settings")]
    public ActionResult<OperatorSaveResponse> Save([FromBody] OperatorSettingsRequest r) => IsOperator ? _svc.Save(r, IsLoopback) : NotOperator();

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
                Messages = { _access.PasswordSet ? "Sign in with the operator password." : "Open this page on the PC running the server (http://localhost)." },
            });
        return _svc.GenerateTagSecret(IsLoopback);
    }

    [HttpPost("setup")]
    public ActionResult<OperatorSaveResponse> Setup([FromBody] OperatorSetupStepRequest r) => IsOperator ? _svc.SetupStep(r, IsLoopback) : NotOperator();

    [HttpPost("servers")]
    public ActionResult<OperatorSaveResponse> Servers([FromBody] OperatorServerListRequest r) => IsOperator ? _svc.Servers(r, IsLoopback) : NotOperator();

    [HttpPost("use-server")]
    public ActionResult<OperatorSaveResponse> UseServer([FromBody] OperatorUseServerRequest r) => IsOperator ? _svc.UseServer(r, IsLoopback) : NotOperator();

    [HttpPost("images/scan")]
    public ActionResult<OperatorImagesResponse> Scan([FromBody] OperatorImagesRequest r) => IsOperator ? _svc.ScanImages(r.Folder) : NotOperator();

    [HttpPost("images/label")]
    public async Task<ActionResult<OperatorImagesResponse>> Label(CancellationToken ct) => IsOperator ? await _svc.RunLabelerAsync(ct) : NotOperator();
}
