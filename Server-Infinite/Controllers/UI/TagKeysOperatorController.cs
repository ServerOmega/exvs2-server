using System.Net;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;

namespace ServerInfinite.Controllers.UI;

/// <summary>
/// [2026-11-22 tag keys] Operator only (same rule as the other operator pages; LAN-only under PublicMatchmaker):
/// list / revoke / reset / trust card server keys, make / list / revoke invite codes, release a pilot claim.
/// docs/TAG-KEYS.md. Never returns a key or a stored hash; a new invite code is returned once.
/// The same actions are on the command line: <c>Server-Infinite tag-keys …</c>.
/// </summary>
[ApiController]
[Route("ui/operator/tag-keys")]
public class TagKeysOperatorController : ControllerBase
{
    private readonly OperatorAccess _access;
    private readonly TagKeyStore _keys;
    private readonly OnlineTagConfigurations _cfg;
    private readonly ILogger<TagKeysOperatorController> _log;

    public TagKeysOperatorController(OperatorAccess access, TagKeyStore keys, IOptions<CardServerConfig> options, ILogger<TagKeysOperatorController> log)
    {
        _access = access;
        _keys = keys;
        _cfg = options.Value.OnlineTag;
        _log = log;
    }

    private IPAddress? Remote => HttpContext.Connection.RemoteIpAddress;
    private string? Session => Request.Headers[OperatorAccess.SessionHeader].FirstOrDefault();
    private bool IsOperator => _access.IsOperator(Remote, Session);
    private ObjectResult NotOperator() => StatusCode(403, new { ok = false, error = "not-operator",
        message = _access.PasswordSet ? "Sign in with the operator password." : "Open this page on the PC running the server (http://localhost)." });

    public sealed class InviteBody
    {
        public int? Uses { get; set; }
        public double? Days { get; set; }
        public string? Note { get; set; }
    }

    [HttpGet]
    public IActionResult Get()
    {
        if (!IsOperator) return NotOperator();
        var now = _keys.UtcNow();
        return Ok(new
        {
            mode = TagAccess.Name(TagAccess.Parse(_cfg.TagAccess)),
            sharedSecretSet = !string.IsNullOrEmpty(_cfg.TagSecret),
            keys = _keys.Keys().Select(k => new
            {
                id = k.Id, serverId = k.ServerId, label = k.Label, createdUtc = k.CreatedUtc, lastSeenUtc = k.LastSeenUtc,
                state = k.Revoked ? "revoked" : k.Trusted ? "trusted" : "active", inviteId = k.InviteId,
                registeredFrom = k.RegisteredFrom, pilots = _keys.PilotClaimCount(k.Id),
            }),
            invites = _keys.Invites().Select(i => new
            {
                id = i.Id, note = i.Note, uses = i.Uses, maxUses = i.MaxUses, createdUtc = i.CreatedUtc, expiresUtc = i.ExpiresUtc,
                state = TagKeysCli.State(i, now),
            }),
        });
    }

    private IActionResult Act(bool ok, string what, string id)
    {
        if (ok) _log.LogInformation("TAG-KEY operator {What} {Id}", what, id);
        return ok ? Ok(new { ok = true }) : NotFound(new { ok = false, error = "not-found" });
    }

    [HttpPost("{id}/revoke")]
    public IActionResult Revoke(string id) => IsOperator ? Act(_keys.Revoke(id), "revoked key", id) : NotOperator();

    [HttpPost("{id}/reset")]
    public IActionResult Reset(string id) => IsOperator ? Act(_keys.Reset(id), "reset key", id) : NotOperator();

    [HttpPost("{id}/trust")]
    public IActionResult Trust(string id, [FromQuery] bool on = true) => IsOperator ? Act(_keys.SetTrusted(id, on), on ? "trusted key" : "untrusted key", id) : NotOperator();

    [HttpPost("pilots/{pilot}/release")]
    public IActionResult Release(uint pilot) => IsOperator ? Act(_keys.ReleasePilot(pilot), "released pilot", pilot.ToString()) : NotOperator();

    [HttpPost("invites")]
    public IActionResult CreateInvite([FromBody] InviteBody? body)
    {
        if (!IsOperator) return NotOperator();
        var (rec, code) = _keys.CreateInvite(body?.Uses ?? _cfg.InviteDefaultUses, body?.Days ?? _cfg.InviteDefaultDays, body?.Note);
        _log.LogInformation("TAG-KEY operator made invite {Id} ({Uses} uses)", rec.Id, rec.MaxUses);
        return Ok(new { ok = true, id = rec.Id, code, maxUses = rec.MaxUses, expiresUtc = rec.ExpiresUtc });
    }

    [HttpPost("invites/{id}/revoke")]
    public IActionResult RevokeInvite(string id) => IsOperator ? Act(_keys.RevokeInvite(id), "revoked invite", id) : NotOperator();
}
