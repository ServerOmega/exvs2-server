using System.Text.Json.Nodes;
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
        // [2026-12-11 room issues] the room view is gone (the cab searched again) but the matchmaker still remembers who was missing and why
        if (room is null)
        {
            var pairTransport = _mm.PairTransportFor(id, Now());
            var pending = _mm.ShuffleRecallFor(id, Now());
            object? pendingRecall = pending is null ? null
                : new { v = 1, action = pending.Action, roomId = pending.RoomId, world = pending.World, reason = pending.Reason };
            if (pairTransport != null && pendingRecall != null)
                return _mm.LastRoomIssuesOf(id) is { } issuesBoth
                    ? Ok(new { inRoom = false, lastRoom = issuesBoth, pairTransport, shuffleRecall = pendingRecall })
                    : Ok(new { inRoom = false, pairTransport, shuffleRecall = pendingRecall });
            if (pairTransport != null)
                return _mm.LastRoomIssuesOf(id) is { } issues
                    ? Ok(new { inRoom = false, lastRoom = issues, pairTransport })
                    : Ok(new { inRoom = false, pairTransport });
            if (pendingRecall != null)
                return _mm.LastRoomIssuesOf(id) is { } lastRecall
                    ? Ok(new { inRoom = false, lastRoom = lastRecall, shuffleRecall = pendingRecall })
                    : Ok(new { inRoom = false, shuffleRecall = pendingRecall });
            return _mm.LastRoomIssuesOf(id) is { } last ? Ok(new { inRoom = false, lastRoom = last }) : Ok(new { inRoom = false });
        }
        // [2026-12-09 relay fallback] the asking card's own relay grant rides along (no extra request); older Clients ignore it
        var relay = _mm.RelayGrantFor(id, Now());
        var recall = _mm.ShuffleRecallFor(id, Now());
        if (recall is null)
            return relay is null ? Ok(new { inRoom = true, room })
                : Ok(new { inRoom = true, room, relay = new { roomId = relay.RoomId, sk = relay.Sk, grant = relay.Grant } });
        var shuffleRecall = new { v = 1, action = recall.Action, roomId = recall.RoomId, world = recall.World, reason = recall.Reason };
        return relay is null ? Ok(new { inRoom = true, room, shuffleRecall })
            : Ok(new { inRoom = true, room, relay = new { roomId = relay.RoomId, sk = relay.Sk, grant = relay.Grant }, shuffleRecall });
    }

    /// <summary>
    /// [2026-11-21 live ping] POST /tag/room/ping: a Client reports P2P RTTs for seats in a room, keyed by the
    /// per-room serial hash (never the raw serial). Optional <c>pk</c> is the reporter's per-room pilot key so the
    /// samples can be reused for later ping-aware pairing. Same X-Tag-Secret as GET. Unknown rooms or keys are ignored.
    /// </summary>
    [HttpPost("ping")]
    public IActionResult Ping([FromBody] RoomPingBody? body)
    {
        if (body is null || body.RoomId == 0 || ((body.Seats is null || body.Seats.Count == 0) && (body.Self is null || body.Self.Count == 0))) return BadRequest();
        var seats = new List<(string Sk, int RttMs, int? MaxMs)>();
        var pre = new List<(string Sk, int RttMs)>();
        foreach (var s in (body.Seats ?? new List<RoomPingSeat>()).Take(8))
        {
            if (s.Sk is not { Length: 16 }) continue;
            // [2026-12-13 ping limit] the game's own pre-battle ping from the reporter's cab: remembered for pairing, not shown as a live ping
            if (s.PreRttMs is int pr) { if (pr > 0) pre.Add((s.Sk, pr)); continue; }
            seats.Add((s.Sk, s.RttMs, s.MaxRttMs));
        }
        // [2026-12-21 ping filters] the ack counts the samples actually kept, so a dropped report is visible to the Client
        var preKept = pre.Count > 0 ? _mm.NoteRoomPreBattle(body.RoomId, body.Pk, pre, Now()) : 0;
        if (seats.Count == 0 && pre.Count > 0 && (body.Self is null || body.Self.Count == 0))
        {
            Response.Headers.CacheControl = "no-store";
            return Ok(new { ok = true, n = preKept });
        }
        // [2026-12-06 room data] "self": the reporting Client's own cabs' live delay / stalls (older Clients send none)
        var self = (body.Self ?? new List<JsonObject>()).Take(16).ToList();
        if (seats.Count == 0 && self.Count == 0) return BadRequest();
        if (seats.Count > 0) _mm.NoteRoomPings(body.RoomId, seats, Now(), body.Pk);
        if (self.Count > 0) _mm.NoteRoomLive(body.RoomId, self, Now());
        Response.Headers.CacheControl = "no-store";
        return Ok(new { ok = true, n = seats.Count });
    }

    /// <summary>
    /// [2026-12-18 max P2P ping] POST /tag/room/peer-rtt: once per battle, after it ends, a Client reports the battle's p50 cab-to-cab RTT
    /// from its card (<c>pk</c>, a seat of this server's own card) to other seats (<c>sk</c>, per-room serial keys), with the number of
    /// samples behind it and a conservative upper bound on the age of the last sample. Only to the card's own home server. Kept in memory
    /// only (hashed card keys, bounded, PingAwarePeerTtlSeconds) for max P2P ping, ping-aware pairing and the measured ping cap.
    /// Same X-Tag-Secret as GET. 400 = malformed; unknown rooms / seats are ignored (n = 0).
    /// </summary>
    [HttpPost("peer-rtt")]
    public IActionResult PeerRtt([FromBody] RoomPeerRttBody? body)
    {
        if (body is null || body.RoomId == 0 || body.Pk is not { Length: 16 } || body.Peers is not { Count: > 0 }) return BadRequest();
        var peers = body.Peers.Take(8).Select(p => (p?.Sk, p?.P50Ms, p?.P95Ms, p?.N, p?.AgeSeconds)).ToList();
        var n = _mm.NoteRoomPeerRtt(body.RoomId, body.Pk, peers, Now());
        Response.Headers.CacheControl = "no-store";
        return Ok(new { ok = true, n });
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

    /// <summary>
    /// [2026-12-16 load exit] POST /tag/room/load-exit: a Client saw its own player's game leave while the match was loading.
    /// <c>pk</c> = that player's per-room pilot key (must be a seat of the room on this server's own card),
    /// <c>kind</c> = "quit" (closed normally), "killed" (process ended, no crash recorded) or "closed" (exit code unreadable).
    /// The room view then shows <c>loadExit</c> on that seat, and <c>loadExitCount</c> (2-99) for recent quit / killed reports.
    /// The other servers of the room are told. Same X-Tag-Secret as GET. Older Clients never call this.
    /// </summary>
    [HttpPost("load-exit")]
    public IActionResult LoadExit([FromBody] RoomLoadExitBody? body)
    {
        if (body is null || body.RoomId == 0 || body.Pk is not { Length: 16 } || Matchmaker.CleanLoadExitKind(body.Kind) is null) return BadRequest();
        var ok = _mm.NoteRoomLoadExit(body.RoomId, body.Pk, body.Kind, Now());
        Response.Headers.CacheControl = "no-store";
        return Ok(new { ok });
    }

    /// <summary>
    /// [2026-12-06 room data] POST /tag/room/report: a Client shares the post-match report of one of its players
    /// (<c>pk</c> = that player's per-room pilot key, a seat of the room). Whitelisted numbers, per-room keys and a suit
    /// name only. The other servers of the room are told. Same X-Tag-Secret as GET.
    /// </summary>
    /// <summary>[2026-12-06 room data] GET /tag/room/suit-names: { suits: { "id": "name" } } from this server's web data
    /// (empty when the server has none). Text only, no pictures.</summary>
    [HttpGet("suit-names")]
    public IActionResult SuitNames([FromServices] IWebHostEnvironment env)
    {
        Response.Headers.CacheControl = "private, max-age=3600";
        return Ok(new { suits = SuitNameCatalog.Load(env.WebRootPath) });
    }

    [HttpPost("report")]
    public IActionResult Report([FromBody] RoomReportBody? body)
    {
        if (body is null || body.RoomId == 0 || body.Pk is not { Length: 16 } || body.Report is null) return BadRequest();
        var ok = _mm.NoteRoomReport(body.RoomId, body.Pk, body.Report, Now());
        Response.Headers.CacheControl = "no-store";
        return Ok(new { ok });
    }

    /// <summary>
    /// [2026-12-06 room data] GET /tag/room/reports/{roomId}?pk=: every report shared for a room, for a Client whose card
    /// sat in it (pk = that card's per-room pilot key). Answers for a while after the room itself is over.
    /// </summary>
    [HttpGet("reports/{roomId}")]
    public IActionResult Reports(string roomId, [FromQuery] string? pk)
    {
        if (!uint.TryParse(roomId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) || id == 0 || pk is not { Length: 16 })
            return BadRequest();
        var list = _mm.RoomReportsFor(id, pk, Now());
        Response.Headers.CacheControl = "no-store";
        return list is null ? Ok(new { known = false, reports = Array.Empty<object>() }) : Ok(new { known = true, reports = list });
    }
}

public sealed class RoomReportBody
{
    public uint RoomId { get; set; }
    public string? Pk { get; set; }
    public JsonObject? Report { get; set; }
}

public sealed class RoomPeerRttBody
{
    /// <summary>Report version (1). Reserved for later changes; v1 servers accept any value.</summary>
    public int V { get; set; }
    public uint RoomId { get; set; }
    /// <summary>The reporting card's per-room pilot key (room view seat <c>pk</c>).</summary>
    public string? Pk { get; set; }
    public List<RoomPeerRttPeer>? Peers { get; set; }
}

public sealed class RoomPeerRttPeer
{
    /// <summary>The other seat's per-room serial key (room view seat <c>sk</c>).</summary>
    public string? Sk { get; set; }
    /// <summary>Battle p50 RTT in ms (1..1000).</summary>
    public int? P50Ms { get; set; }
    /// <summary>[2026-12-19] Optional battle p95 RTT in ms (logged; used for pair separation only with ConnectionFilter.PairSeparateMetric "p95").
    /// v1 Clients may omit it.</summary>
    public int? P95Ms { get; set; }
    /// <summary>RTT samples behind the p50 (at least ConnectionFilter.PeerRttMinSamples).</summary>
    public int? N { get; set; }
    /// <summary>Upper bound on seconds since the last sample (0..ConnectionFilter.PeerRttMaxAgeSeconds). Omit the peer when unknown.</summary>
    public double? AgeSeconds { get; set; }
}

public sealed class RoomDropBody
{
    public uint RoomId { get; set; }
    public string? Pk { get; set; }
    public List<string>? Dropped { get; set; }
}

public sealed class RoomLoadExitBody
{
    public uint RoomId { get; set; }
    public string? Pk { get; set; }
    public string? Kind { get; set; }
}

public sealed class RoomPingBody
{
    public uint RoomId { get; set; }
    /// <summary>[2026-11-29] Optional reporter per-room pilot key. Older Clients omit it; the matchmaker then infers
    /// the reporter when exactly one human seat is missing from <see cref="Seats"/>.</summary>
    public string? Pk { get; set; }
    public List<RoomPingSeat>? Seats { get; set; }
    /// <summary>[2026-12-06 room data] The reporting Client's own cabs: sk, delay, startDelay, stallEvents, stallFrames.</summary>
    public List<JsonObject>? Self { get; set; }
}

public sealed class RoomPingSeat
{
    public string? Sk { get; set; }
    public int RttMs { get; set; }
    public int? MaxRttMs { get; set; }
    /// <summary>[2026-12-13 ping limit] Optional: the game's own pre-battle ping (CheckCommunication) from the reporter's cab (<c>pk</c>) to this
    /// seat, in ms. Newer Clients send it with <see cref="RttMs"/> set to the same number, so older matchmakers keep it as an ordinary sample.</summary>
    public int? PreRttMs { get; set; }
}
