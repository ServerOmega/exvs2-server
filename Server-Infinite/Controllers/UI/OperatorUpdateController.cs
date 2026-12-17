using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Controllers.UI;

/// <summary>Operator Update page. A password session is required. It only starts the signed updater the timer already runs.</summary>
[ApiController]
[Route("ui/operator/update")]
public class OperatorUpdateController : ControllerBase
{
    private readonly OperatorAccess _access;
    private readonly OperatorUpdateService _updates;

    public OperatorUpdateController(OperatorAccess access, OperatorUpdateService updates)
    {
        _access = access;
        _updates = updates;
    }

    private bool SignedIn => _access.Can(HttpContext, OperatorPermissions.Updates);
    private bool IsAdmin => _access.IsAdmin(HttpContext);

    private ObjectResult Denied() => StatusCode(403, new OperatorSaveResponse
    {
        Status = "NotOperator",
        Messages = { _access.PasswordSet ? "Sign in with the operator password." : "Open this page on the PC running the server (http://localhost)." },
    });

    [HttpGet]
    public ActionResult<OperatorUpdateStatusResponse> Get()
    {
        if (!SignedIn) return Denied();
        Response.Headers.CacheControl = "no-store";
        return _updates.View();
    }

    [HttpPost("check")]
    public async Task<ActionResult<OperatorUpdateActionResponse>> Check(CancellationToken ct)
    {
        if (!SignedIn) return Denied();
        var view = await _updates.CheckNow(ct);
        return new OperatorUpdateActionResponse { Started = true, Status = "ok", Message = "Checked the release list.", View = view };
    }

    [HttpPost("run")]
    public ActionResult<OperatorUpdateActionResponse> Run([FromBody] OperatorUpdateRunRequest? body)
    {
        if (!SignedIn) return Denied();
        if (!IsAdmin) return Denied();
        if (!IsAdmin) return Denied();
        return _updates.UpdateNow(body?.ConfirmBusy == true);
    }

    [HttpPost("enabled")]
    public ActionResult<OperatorUpdateActionResponse> Enabled([FromBody] OperatorUpdateEnabledRequest? body)
    {
        if (!SignedIn) return Denied();
        if (!IsAdmin) return Denied();
        if (!IsAdmin) return Denied();
        return _updates.SetEnabled(body?.Enabled == true);
    }
}
