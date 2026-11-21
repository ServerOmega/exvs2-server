using Microsoft.AspNetCore.Mvc;
using ServerInfinite.HubPass;

namespace ServerInfinite.Controllers;

/// <summary>
/// [exvs2-lobbies 2026-11-20 card sign-in] GET /hub/pass-key (public pass key for hubs) and POST /hub/pass (a short-lived
/// pass for the card that signed the request). Public under PublicMatchmaker when HubPass.Enabled; rate-limited per
/// source address by SecurityGuardMiddleware. 404 while HubPass is off. docs/LM-HUB.md "Card sign-in".
/// </summary>
[ApiController]
[Route("hub")]
public class HubPassController : ControllerBase
{
    private readonly HubPassService _svc;
    public HubPassController(HubPassService svc) => _svc = svc;

    [HttpGet("pass-key")]
    public IActionResult Key()
    {
        if (!_svc.Enabled) return NotFound();
        Response.Headers.CacheControl = "public, max-age=300";
        return Ok(_svc.KeyView());
    }

    [HttpPost("pass")]
    [RequestSizeLimit(4096)]
    public IActionResult Pass([FromBody] HubPassCrypto.PassRequest? req)
    {
        var ip = ServerInfinite.Lobbies.NetworkAccess.Normalize(HttpContext.Connection.RemoteIpAddress)?.ToString() ?? "?";
        var r = _svc.Issue(req, ip);
        if (r.Status != 200) return StatusCode(r.Status, new { ok = false, error = r.Error });
        Response.Headers.CacheControl = "no-store";
        return Ok(new { ok = true, pass = r.Pass, exp = r.Exp, iss = _svc.Issuer });
    }
}
