using System.Net;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.LmHubAdmin;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Controllers.UI;

/// <summary>
/// [exvs2-lobbies 2026-11-19] Operator only (docs/LM-HUB.md): the relay hub's LM catalog (lms.json), the managed hub,
/// and the LmBrowser / LmHub settings. Same access rule as <see cref="OperatorController"/>: a browser on this PC or an
/// operator password session (X-Operator-Session). Replies never contain a join code, serial or token.
/// </summary>
[ApiController]
[Route("ui/operator/lms")]
public class LmHubOperatorController : BaseController<LmHubOperatorController>
{
    private readonly OperatorAccess _access;
    private readonly LmHubService _svc;

    public LmHubOperatorController(OperatorAccess access, LmHubService svc)
    {
        _access = access;
        _svc = svc;
    }

    private IPAddress? Remote => HttpContext.Connection.RemoteIpAddress;
    private string? Session => Request.Headers[OperatorAccess.SessionHeader].FirstOrDefault();
    private bool IsOperator => _access.IsOperator(Remote, Session);
    private bool IsLoopback => _access.IsLoopbackOperator(Remote);

    private ObjectResult NotOperator() => StatusCode(403, new LmCatalogSaveResponse
    {
        Status = "NotOperator",
        Messages = { _access.PasswordSet ? "Sign in with the operator password." : "Open this page on the PC running the server (http://localhost)." },
    });

    [HttpGet]
    public ActionResult<LmCatalogView> Get() => IsOperator ? _svc.View(IsLoopback) : NotOperator();

    [HttpPost]
    public ActionResult<LmCatalogSaveResponse> Edit([FromBody] LmCatalogEditRequest r) => IsOperator ? _svc.Edit(r, IsLoopback) : NotOperator();

    [HttpPost("hub")]
    public ActionResult<LmCatalogSaveResponse> Hub([FromBody] LmHubActionRequest r) => IsOperator ? _svc.HubAction(r, IsLoopback) : NotOperator();

    [HttpPost("settings")]
    public ActionResult<LmCatalogSaveResponse> Settings([FromBody] LmSettingsRequest r) => IsOperator ? _svc.SaveSettings(r, IsLoopback) : NotOperator();
}
