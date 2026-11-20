using System.Net;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.MasterList;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Controllers.UI;

/// <summary>[exvs2-lobbies 2026-11-19] Operator only (docs/MASTER-SERVER.md): master server publishing settings and status.
/// Same access rule as the other operator pages. The server key is write-only.</summary>
[ApiController]
[Route("ui/operator/master")]
public class MasterServerOperatorController : BaseController<MasterServerOperatorController>
{
    private readonly OperatorAccess _access;
    private readonly MasterServerService _svc;

    public MasterServerOperatorController(OperatorAccess access, MasterServerService svc)
    {
        _access = access;
        _svc = svc;
    }

    private IPAddress? Remote => HttpContext.Connection.RemoteIpAddress;
    private string? Session => Request.Headers[OperatorAccess.SessionHeader].FirstOrDefault();
    private bool IsOperator => _access.IsOperator(Remote, Session);
    private bool IsLoopback => _access.IsLoopbackOperator(Remote);

    private ObjectResult NotOperator() => StatusCode(403, new MasterServerSaveResponse
    {
        Status = "NotOperator",
        Messages = { _access.PasswordSet ? "Sign in with the operator password." : "Open this page on the PC running the server (http://localhost)." },
    });

    [HttpGet]
    public ActionResult<MasterServerView> Get() => IsOperator ? _svc.View(IsLoopback) : NotOperator();

    [HttpPost]
    public ActionResult<MasterServerSaveResponse> Save([FromBody] MasterServerSettingsRequest r) => IsOperator ? _svc.Save(r, IsLoopback) : NotOperator();

    [HttpPost("publish")]
    public ActionResult<MasterServerSaveResponse> Publish() => IsOperator ? _svc.PublishNow(IsLoopback) : NotOperator();
}
