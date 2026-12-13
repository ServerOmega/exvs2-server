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
/// <item><c>GET /tag/keys/mine</c> (key optional in X-Tag-Secret): <c>{ ok, keys: [{ id, name, createdUtc, lastSeenUtc, current,
/// inUse }], max }</c>, the keys registered from the caller's own address (or from the address its own valid key was
/// registered from). Never a key secret, hash or address.</item>
/// <item><c>POST /tag/keys/revoke</c> <c>{ ids: [...], includeInUse? }</c>: forgets those of the caller's own keys, except the
/// one it presents; <c>{ ok, revoked, skippedInUse, skippedCurrent, notFound, remaining }</c>. Logs <c>TAG-KEY self-revoke n=K</c>.</item>
/// No secret needed (SecurityGuardMiddleware skips it for /tag/keys); POST register has its own per-IP hourly limit
/// (revoke does not use it; both share the normal per-address /tag limiter).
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

    public sealed class RevokeBody
    {
        public List<string>? Ids { get; set; }
        /// <summary>true = also remove keys seen in the last few minutes (the player picked them by hand).</summary>
        public bool IncludeInUse { get; set; }
    }

    private string? CallerSource => NetworkAccess.Normalize(HttpContext.Connection.RemoteIpAddress)?.ToString();

    /// <summary>The keys the caller may manage: those registered from its own address, plus those from the address its own
    /// valid key came from. No key needed, so a player stuck at "source-full" can still clean up.</summary>
    [HttpGet("mine")]
    public IActionResult Mine()
    {
        if (Mode == TagAccessMode.LegacyOnly)
            return StatusCode(403, new { ok = false, error = "registration-closed", message = "This matchmaker does not hand out keys." });
        var presented = Request.Headers[NetworkAccess.TagSecretHeader].ToString();
        var list = _keys.OwnKeys(CallerSource, TagKeyStore.LooksLikeKey(presented) ? presented : null);
        return Ok(new
        {
            ok = true,
            keys = list.Select(k => new { id = k.Id, name = k.Name, createdUtc = k.CreatedUtc, lastSeenUtc = k.LastSeenUtc, current = k.Current, inUse = k.InUse }),
            max = _keys.MaxKeysPerSource,
        });
    }

    [HttpPost("revoke")]
    public IActionResult Revoke([FromBody] RevokeBody? body)
    {
        if (Mode == TagAccessMode.LegacyOnly)
            return StatusCode(403, new { ok = false, error = "registration-closed", message = "This matchmaker does not hand out keys." });
        if (body?.Ids is null || body.Ids.Count == 0 || body.Ids.Count > TagKeyStore.MaxSelfRevokeIds)
            return BadRequest(new { ok = false, error = "bad-request", message = "Name 1 to " + TagKeyStore.MaxSelfRevokeIds + " keys." });
        var presented = Request.Headers[NetworkAccess.TagSecretHeader].ToString();
        var key = TagKeyStore.LooksLikeKey(presented) ? presented : null;
        var r = _keys.SelfRevoke(CallerSource, key, body.Ids, body.IncludeInUse);
        if (r.Revoked > 0)
            _log.LogInformation("TAG-KEY self-revoke n={Count} from {Source}", r.Revoked, NetworkAccess.MaskIp(CallerSource));
        return Ok(new { ok = true, revoked = r.Revoked, skippedInUse = r.SkippedInUse, skippedCurrent = r.SkippedCurrent, notFound = r.NotFound,
            remaining = _keys.OwnKeys(CallerSource, key).Count });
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
