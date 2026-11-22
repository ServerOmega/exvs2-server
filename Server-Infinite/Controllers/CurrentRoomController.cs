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

    /// <summary>
    /// [2026-11-21 live ping] POST /tag/room/ping: a Client reports P2P RTTs for seats in a room, keyed by the
    /// per-room serial hash (never the raw serial). Same X-Tag-Secret as GET. Unknown rooms or keys are ignored.
    /// </summary>
    [HttpPost("ping")]
    public IActionResult Ping([FromBody] RoomPingBody? body)
    {
        if (body is null || body.RoomId == 0 || body.Seats is null || body.Seats.Count == 0) return BadRequest();
        var seats = new List<(string Sk, int RttMs, int? MaxMs)>();
        foreach (var s in body.Seats.Take(8))
        {
            if (s.Sk is not { Length: 16 }) continue;
            seats.Add((s.Sk, s.RttMs, s.MaxRttMs));
        }
        if (seats.Count == 0) return BadRequest();
        _mm.NoteRoomPings(body.RoomId, seats, Now());
        Response.Headers.CacheControl = "no-store";
        return Ok(new { ok = true, n = seats.Count });
    }

    /// <summary>
    /// [2026-11-22 batch] POST /tag/room/drop: a Client's cab saved a failed battle for this room (the game's
    /// SaveFailedBattleLogOn). <c>pk</c> = the reporting card's per-room pilot key (must be a seat of the room),
    /// <c>dropped</c> = the per-room pilot keys the game marked at fault (may be empty: someone dropped, unknown who).
    /// The room view then says ended "drop" and marks those seats; other servers of the room are told. No ids.
    /// </summary>
    [HttpPost("drop")]
    public IActionResult Drop([FromBody] RoomDropBody? body)
    {
        if (body is null || body.RoomId == 0 || body.Pk is not { Length: 16 }) return BadRequest();
        var ok = _mm.NoteRoomDrop(body.RoomId, (body.Dropped ?? new List<string>()).Take(8).Where(x => x is { Length: 16 }).ToList(), body.Pk, Now());
        Response.Headers.CacheControl = "no-store";
        return Ok(new { ok });
    }
}

public sealed class RoomDropBody
{
    public uint RoomId { get; set; }
    public string? Pk { get; set; }
    public List<string>? Dropped { get; set; }
}

public sealed class RoomPingBody
{
    public uint RoomId { get; set; }
    public List<RoomPingSeat>? Seats { get; set; }
}

public sealed class RoomPingSeat
{
    public string? Sk { get; set; }
    public int RttMs { get; set; }
    public int? MaxRttMs { get; set; }
}
