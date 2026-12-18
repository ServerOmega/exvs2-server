using System.Net;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Federation;
using ServerInfinite.Operator;

namespace ServerInfinite.Controllers.UI;

/// <summary>
/// [exvs2-lobbies 2026-11-23 federation trust T0] Operator only (same rule as the other operator pages): the signed match
/// log's counts (agree / mismatch / missing / waiting, per peer) and, on request, a full chain check. Counts and ids
/// only: no names, card ids, addresses or keys. docs/FEDERATION-MATCHLOG.md.
/// </summary>
[ApiController]
[Route("ui/operator/matchlog")]
public class MatchLogOperatorController : ControllerBase
{
    private readonly OperatorAccess _access;
    private readonly FederationNode? _node;

    public MatchLogOperatorController(OperatorAccess access, FederationNode? node = null)
    {
        _access = access;
        _node = node;
    }

    private IPAddress? Remote => HttpContext.Connection.RemoteIpAddress;
    private string? Session => Request.Headers[OperatorAccess.SessionHeader].FirstOrDefault();

    [HttpGet]
    public IActionResult Get([FromQuery] bool verify = false)
    {
        if (!_access.Can(HttpContext, OperatorPermissions.MatchLog))
            return StatusCode(403, new { ok = false, error = "not-operator" });
        Response.Headers.CacheControl = "no-store";
        var json = _node?.Watch?.StatusJson(verify) ?? new System.Text.Json.Nodes.JsonObject { ["enabled"] = false };
        return Content(json.ToJsonString(), "application/json");
    }
}
