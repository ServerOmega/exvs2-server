using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Controllers.UI;

/// <summary>[2026-12-17 all options] GET ui/operator/options (config_view), POST ui/operator/options (per-option edit
/// permission), POST ui/operator/options/restart ("restart"). docs/SERVER-ACCOUNTS.md.</summary>
[ApiController]
[Route("ui/operator/options")]
public class ConfigOptionsController : ControllerBase
{
    private readonly OperatorAccess _access;
    private readonly ConfigOptionsService _svc;
    private readonly ServerRestart? _restart;
    private readonly OperatorAuditLog? _audit;

    public ConfigOptionsController(OperatorAccess access, ConfigOptionsService svc, ServerRestart? restart = null, OperatorAuditLog? audit = null)
    {
        _access = access;
        _svc = svc;
        _restart = restart;
        _audit = audit;
    }

    [HttpGet]
    public ActionResult<ConfigOptionsView> Get()
    {
        var me = _access.Resolve(HttpContext);
        if (me is null || !ConfigOptionsService.CanView(me)) return StatusCode(403, new ConfigOptionsView { Message = _access.DeniedMessage(me) });
        Response.Headers.CacheControl = "no-store";
        var v = _svc.View(me);
        v.CanRestart = me.Can(OperatorPermissions.Restart) && _restart is not null;
        return v;
    }

    [HttpPost]
    public ActionResult<ConfigSaveResponse> Save([FromBody] ConfigSaveRequest r)
    {
        var me = _access.Resolve(HttpContext);
        if (me is null || !ConfigOptionsService.CanView(me)) return StatusCode(403, new ConfigSaveResponse { Messages = { _access.DeniedMessage(me) } });
        var res = _svc.Save(me, r);
        return res.Success ? res : StatusCode(400, res);
    }

    [HttpPost("restart")]
    public ActionResult<ConfigSaveResponse> Restart()
    {
        var me = _access.Resolve(HttpContext);
        if (me?.Can(OperatorPermissions.Restart) != true || _restart is null) return StatusCode(403, new ConfigSaveResponse { Messages = { _access.DeniedMessage(me) } });
        _audit?.Add(me.Username, "restarted the server");
        return new ConfigSaveResponse { Success = true, Messages = { _restart.Restart() } };
    }
}
