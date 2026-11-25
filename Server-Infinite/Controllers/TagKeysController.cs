using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ServerInfinite.Lobbies;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Controllers;

/// <summary>
/// [2026-11-22 tag keys] Card servers get their own /tag key here instead of a pasted shared secret (docs/TAG-KEYS.md).
/// <list type="bullet">
/// <item><c>GET /tag/keys/info</c>: <c>{ mode: "open" | "invite" | "legacy-only" }</c>.</item>
/// <item><c>GET /tag/keys/check</c> (key in X-Tag-Secret): <c>{ state: "valid" | "revoked" | "unknown" | "shared" }</c>.</item>
/// <item><c>POST /tag/keys/register</c> <c>{ serverId, label, invite? }</c>: <c>{ ok, key, keyId }</c> once; errors
/// <c>{ ok:false, error, message }</c> with error = invite-required / invite-invalid / registration-closed /
/// server-id-taken / revoked / full / bad-request.</item>
/// </list>
/// No secret needed (SecurityGuardMiddleware skips it for /tag/keys); POST has its own per-IP hourly limit.
/// A caller that sends its current key (or the shared secret) in X-Tag-Secret rotates it / gets a trusted key.
/// The key is in the reply only; it is never logged.
/// </summary>
[ApiController]
[Route("tag/keys")]
public class TagKeysController : ControllerBase
{
    private readonly TagKeyStore _keys;
    private readonly OnlineTagConfigurations _cfg;
    private readonly ILogger<TagKeysController> _log;

    public TagKeysController(TagKeyStore keys, IOptions<CardServerConfig> options, ILogger<TagKeysController> log)
    {
        _keys = keys;
        _cfg = options.Value.OnlineTag;
        _log = log;
    }

    private TagAccessMode Mode => TagAccess.Parse(_cfg.TagAccess);

    public sealed class RegisterBody
    {
        public int ServerId { get; set; }
        public string? Label { get; set; }
        public string? Invite { get; set; }
    }

    [HttpGet("info")]
    public IActionResult Info() => Ok(new { mode = TagAccess.Name(Mode), version = 1 });

    /// <summary>State of the key in X-Tag-Secret: valid / revoked / unknown (a reset key or another server's), or
    /// "shared" when it is this matchmaker's shared secret. Lets a card server whose /tag calls get 401 decide whether to
    /// register again (unknown) or stop (revoked). Never echoes the key.</summary>
    [HttpGet("check")]
    public IActionResult Check()
    {
        var presented = Request.Headers[NetworkAccess.TagSecretHeader].ToString();
        if (!string.IsNullOrEmpty(_cfg.TagSecret) && NetworkAccess.SecretEquals(_cfg.TagSecret, presented))
            return Ok(new { state = "shared", mode = TagAccess.Name(Mode) });
        var st = Mode == TagAccessMode.LegacyOnly || !TagKeyStore.LooksLikeKey(presented) ? TagKeyState.Unknown : _keys.StateOf(presented);
        return Ok(new { state = st.ToString().ToLowerInvariant(), mode = TagAccess.Name(Mode) });
    }

    [HttpPost("register")]
    public IActionResult Register([FromBody] RegisterBody? body)
    {
        if (body is null) return BadRequest(new { ok = false, error = "bad-request", message = "Body required." });
        var presented = Request.Headers[NetworkAccess.TagSecretHeader].ToString();
        var legacy = !string.IsNullOrEmpty(_cfg.TagSecret) && NetworkAccess.SecretEquals(_cfg.TagSecret, presented);
        var fullSource = NetworkAccess.Normalize(HttpContext.Connection.RemoteIpAddress)?.ToString();
        var source = NetworkAccess.MaskIp(fullSource);
        var r = _keys.Register(Mode, body.ServerId, body.Label, body.Invite,
            TagKeyStore.LooksLikeKey(presented) ? presented : null, legacy, source, fullSource);
        if (r.Status != TagRegisterStatus.Ok)
        {
            _log.LogInformation("TAG-KEY register refused ({Error}) server id {ServerId} from {Source}", r.Error, body.ServerId, source);
            return StatusCode(r.HttpStatus, new { ok = false, error = r.Error, message = r.Message, mode = TagAccess.Name(Mode) });
        }
        _log.LogInformation("TAG-KEY {Action} key {KeyId} server id {ServerId} label {Label} from {Source}{Trusted}",
            r.Rotated ? "rotated" : "registered", r.Record!.Id, r.Record.ServerId, r.Record.Label, source, r.Record.Trusted ? " (trusted)" : "");
        return Ok(new { ok = true, key = r.Key, keyId = r.Record.Id, serverId = r.Record.ServerId, rotated = r.Rotated, mode = TagAccess.Name(Mode) });
    }
}
