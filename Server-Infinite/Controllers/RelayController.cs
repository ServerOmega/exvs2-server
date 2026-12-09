using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Matchmaking;

namespace ServerInfinite.Controllers;

/// <summary>
/// [2026-12-09 relay fallback] GET /tag/relay/{pilotId}: the relay grant for this card's seat in its current room, for
/// that card's own Client (same /tag secret and card proof rules as /tag/room). The Client writes the grant into the
/// cab's game folder (the seat's per-room serial key <c>sk</c> says which cab) and the hook uses it only for a pair of
/// cabs that can't reach each other directly. 404 = this matchmaker has no relay. The same grant also rides along on
/// GET /tag/room/{pilotId} (field <c>relay</c>), which is what the Client uses, so it costs no extra request.
/// </summary>
[ApiController]
[Route("tag/relay")]
public class RelayController : ControllerBase
{
    private readonly Matchmaker _mm;
    public RelayController(Matchmaker mm) { _mm = mm; }

    private static double Now() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    [HttpGet("{pilotId}")]
    public IActionResult Get(string pilotId)
    {
        if (!uint.TryParse(pilotId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) || id == 0)
            return BadRequest();
        Response.Headers.CacheControl = "no-store";
        if (_mm.Relay is null) return NotFound();
        var g = _mm.RelayGrantFor(id, Now());
        return g is null ? Ok(new { relay = false }) : Ok(new { relay = true, roomId = g.RoomId, sk = g.Sk, grant = g.Grant });
    }
}
