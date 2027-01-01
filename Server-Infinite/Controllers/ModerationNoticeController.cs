using System.Text.Json.Serialization;
using Exvs2.Master.Protocol;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Moderation;

namespace ServerInfinite.Controllers;

/// <summary>
/// What the Client reads when a player might be banned or timed out.
/// POST /moderation/v1/check with JSON <c>{"accessCode":"...","pilotId":123}</c> (either may be omitted).
/// The connection's own address is always checked. HTTP 200 either way:
/// <c>{"blocked":false}</c> or <c>{"blocked":true,"error":"card_timeout","message":"...","reason":"...","until":"...Z","scope":"local","kind":"card-timeout"}</c>.
/// The same <c>message</c> is the game reply's <c>error_msg</c> with <c>error = ERR_USER_LOCKED</c> (4),
/// and the match reply's headers when <c>code = ERR_MAINTENANCE</c> (102). See docs/MODERATION.md.
/// </summary>
[ApiController]
[Route("moderation/v1")]
public class ModerationNoticeController : ControllerBase
{
    private readonly ModerationGate _gate;
    public ModerationNoticeController(ModerationGate gate) => _gate = gate;

    public sealed class CheckBody
    {
        public string? AccessCode { get; set; }
        public uint PilotId { get; set; }
    }

    public sealed class ClearBody
    {
        public bool Blocked { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Error { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Message { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Reason { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Until { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Scope { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Kind { get; set; }
    }

    [HttpPost("check")]
    [RequestSizeLimit(8192)]
    public ActionResult<ClearBody> Check([FromBody] CheckBody? body)
    {
        Response.Headers.CacheControl = "no-store";
        var hit = _gate.ForCheck(ModerationGate.Source(HttpContext), body?.AccessCode, body?.PilotId ?? 0);
        if (hit is null) return new ClearBody { Blocked = false };
        hit.WriteHeaders(Response);
        return new ClearBody
        {
            Blocked = true, Error = hit.Error, Message = hit.Message, Reason = hit.Reason, Until = hit.Until, Scope = hit.Scope, Kind = hit.Kind,
        };
    }
}
