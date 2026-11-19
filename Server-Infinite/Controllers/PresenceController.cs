using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Matchmaking;

namespace ServerInfinite.Controllers;

/// <summary>
/// [exvs2-lobbies 2026-11-18] Card servers report a card that is in (POST /tag/presence). Same /tag secret as the
/// rest of /tag. The body may include a wire pilot id for joining; that id is never served on GET /players.
/// </summary>
[ApiController]
[Route("tag")]
public class PresenceController : ControllerBase
{
    private readonly PlayerPresenceStore _store;

    public PresenceController(PlayerPresenceStore store)
    {
        _store = store;
    }

    [HttpPost("presence")]
    public IActionResult Post([FromBody] PresenceReport? report)
    {
        if (report is null || report.PilotId == 0) return BadRequest();
        _store.Upsert(report, System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency);
        return Ok(new { ok = true });
    }
}
