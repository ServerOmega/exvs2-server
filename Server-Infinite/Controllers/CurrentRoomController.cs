using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Matchmaking;

namespace ServerInfinite.Controllers;

/// <summary>
/// [exvs2-lobbies 2026-11-20 current room] GET /tag/room/{pilotId}: the room one of this server's cards is in right now,
/// for that card's own Client (same /tag secret as presence). Per seat: team side, name (none when the player hides from
/// the player list), region, server, bars, wired / Wi-Fi / unknown, relay quality, favorite suit / class flair, plus two
/// per-room hashes the Client uses to put the game's own post-match numbers on the right seat. Never pilot / card ids,
/// pcb serials or addresses. Cross-server rooms: the host's view of every seat; the other homes get it with the commit.
/// The suit a player actually picked is not known here (the game never tells the matchmaker); the Client fills it in
/// from the match result.
/// </summary>
[ApiController]
[Route("tag/room")]
public class CurrentRoomController : ControllerBase
{
    private readonly Matchmaker _mm;
    public CurrentRoomController(Matchmaker mm) { _mm = mm; }

    private static double Now() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    [HttpGet("{pilotId}")]
    public IActionResult Get(string pilotId)
    {
        if (!uint.TryParse(pilotId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) || id == 0)
            return BadRequest();
        var room = _mm.CurrentRoomOf(id, Now());
        Response.Headers.CacheControl = "no-store";
        return room is null ? Ok(new { inRoom = false }) : Ok(new { inRoom = true, room });
    }
}
