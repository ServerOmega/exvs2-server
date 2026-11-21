using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Matchmaking;

namespace ServerInfinite.Controllers;

/// <summary>
/// Shared matchmaker API for cross-server online-tag invites. No card secrets are accepted or logged.
/// Card servers (and the WebUI through them) call these endpoints; cabinets do not.
/// Security hardening 2026-11-15: every /tag request must carry OnlineTag.TagSecret in X-Tag-Secret (checked by
/// Middlewares/SecurityGuardMiddleware before this controller runs; LAN-only when no secret is configured), is rate
/// limited per source IP, and partner codes are logged masked (AB******).
/// </summary>
[ApiController]
[Route("tag")]
public class TagInviteController : ControllerBase
{
    private readonly TagInviteStore _store;
    private readonly Matchmaker _mm;
    private readonly ILogger<TagInviteController> _log;
    private readonly FriendStore? _friends;

    public TagInviteController(TagInviteStore store, Matchmaker mm, ILogger<TagInviteController> log, FriendStore? friends = null)
    {
        _store = store;
        _mm = mm;
        _log = log;
        _friends = friends;
    }

    public sealed class CreateRequest
    {
        public uint PilotId { get; set; }
        public string Name { get; set; } = "";
    }

    public sealed class JoinRequest
    {
        public string Code { get; set; } = "";
        public uint PilotId { get; set; }
        public string Name { get; set; } = "";
    }

    public sealed class RegisterRequest
    {
        public uint AmId { get; set; }
        public string[] Codes { get; set; } = Array.Empty<string>();
    }

    public sealed class NameRequest
    {
        public uint PilotId { get; set; }
        public string Name { get; set; } = "";
    }

    public sealed class DeleteRequest
    {
        public uint PilotId { get; set; }
    }

    public sealed class SettingsRequest
    {
        public uint PilotId { get; set; }
        public string TeamName { get; set; } = "";
        public uint BackgroundPartsId { get; set; }
        public uint EffectId { get; set; }
        public uint EmblemId { get; set; }
        public uint BgmId { get; set; }
        public uint NameColorId { get; set; }
    }

    [HttpPost("invites")]
    public IActionResult Create([FromBody] CreateRequest body)
    {
        if (body.PilotId == 0) return BadRequest(new { error = "pilotId is required." });
        try
        {
            var code = _store.Create(body.PilotId, body.Name ?? "");
            _log.LogInformation("tag invite created for pilot {PilotId}", body.PilotId);
            return Ok(new { code });
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("invites/join")]
    public IActionResult Join([FromBody] JoinRequest body)
    {
        if (body.PilotId == 0 || string.IsNullOrWhiteSpace(body.Code))
            return BadRequest(new { error = "code and pilotId are required." });
        try
        {
            var inv = _store.Join(body.Code, body.PilotId, body.Name ?? "");
            _log.LogInformation("tag invite {Code} joined by pilot {PilotId}", TagInviteStore.MaskCode(inv.Code), body.PilotId);
            return Ok(inv);
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("invites/{code}")]
    public IActionResult Get(string code)
    {
        var inv = _store.Get(code);
        return inv is null ? NotFound() : Ok(inv);
    }

    [HttpGet("invites/for/{pilotId}")]
    public IActionResult ForPilot(uint pilotId) => Ok(_store.ForPilot(pilotId));

    [HttpPost("invites/{code}/settings")]
    public IActionResult Settings(string code, [FromBody] SettingsRequest body)
    {
        if (body.PilotId == 0 || string.IsNullOrWhiteSpace(code))
            return BadRequest(new { error = "code and pilotId are required." });
        try
        {
            var inv = _store.UpdateSettings(code, body.PilotId, new TagTeamSettings
            {
                TeamName = body.TeamName ?? "",
                BackgroundPartsId = body.BackgroundPartsId,
                EffectId = body.EffectId,
                EmblemId = body.EmblemId,
                BgmId = body.BgmId,
                NameColorId = body.NameColorId,
            });
            _log.LogInformation("tag invite {Code} settings updated by pilot {PilotId}", TagInviteStore.MaskCode(inv.Code), body.PilotId);
            return Ok(inv);
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Rename fix: a card server reports a card's current player name on every tag-team sync; the store updates
    /// creatorName / partnerName in every invite of that pilot. Names are trimmed, control characters dropped and
    /// cut to <see cref="TagInviteStore.MaxNameLength"/>; a name longer than 64 characters is refused.
    /// </summary>
    [HttpPost("names")]
    public IActionResult Name([FromBody] NameRequest body)
    {
        if (body.PilotId == 0) return BadRequest(new { error = "pilotId is required." });
        if (string.IsNullOrWhiteSpace(body.Name)) return BadRequest(new { error = "name is required." });
        if (body.Name.Length > 2 * TagInviteStore.MaxNameLength) return BadRequest(new { error = "name is too long." });
        var changed = _store.UpdateName(body.PilotId, body.Name);
        _friends?.UpdateName(body.PilotId, body.Name);   // friends 2026-11-15: the Friends page shows current names too
        if (changed > 0) _log.LogInformation("tag invites: name updated for pilot {PilotId} in {Count} invite(s)", body.PilotId, changed);
        return Ok(new { ok = true, updated = changed });
    }

    /// <summary>
    /// Team delete: either partner removes the code (invite + am_id registrations). Unknown / already deleted
    /// codes answer 200 with deleted=false so a retry is harmless; a non-partner gets 400.
    /// </summary>
    [HttpPost("invites/{code}/delete")]
    public IActionResult Delete(string code, [FromBody] DeleteRequest body)
    {
        if (body.PilotId == 0 || string.IsNullOrWhiteSpace(code))
            return BadRequest(new { error = "code and pilotId are required." });
        try
        {
            var deleted = _store.Delete(code, body.PilotId);
            _log.LogInformation("tag invite {Code} delete by pilot {PilotId}: {Result}", TagInviteStore.MaskCode(code),
                body.PilotId, deleted ? "deleted" : "not found");
            return Ok(new { ok = true, deleted });
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("register")]
    public IActionResult Register([FromBody] RegisterRequest body)
    {
        if (body.AmId == 0) return BadRequest(new { error = "amId is required." });
        _mm.RegisterTagSearch(body.AmId, body.Codes ?? Array.Empty<string>());
        // only codes that exist and that this am_id created or joined are kept (TagInviteStore.RegisterSearch)
        return Ok(new { ok = true, accepted = _store.CodesForAm(body.AmId).Count });
    }
}
