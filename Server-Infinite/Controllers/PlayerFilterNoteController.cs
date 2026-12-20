using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Matchmaking;

namespace ServerInfinite.Controllers;

/// <summary>
/// [2026-12-15 player list filter note] POST /tag/players/filtered: which of the listed players the caller's card can't be matched with
/// because of their connection filters (<see cref="PlayerFilterNote"/>). Same /tag secret, rate limit and allowlist as the rest of /tag
/// (SecurityGuardMiddleware), so only a card server that holds the secret can ask, and only about its own pilot. The reply is names and
/// profile keys the public list already shows, nothing about the filters themselves. Answers
/// <c>{ ok, enabled: false }</c> when this server doesn't use the connection filter or has no presence for the pilot, so a Client shows no note.
/// </summary>
[ApiController]
[Route("tag/players")]
public class PlayerFilterNoteController : ControllerBase
{
    public sealed class Ask { public uint PilotId { get; set; } }

    private readonly PlayerListStatus _list;
    private readonly ConnectionFilterService? _conn;
    private readonly Matchmaker? _mm;

    public PlayerFilterNoteController(PlayerListStatus list, ConnectionFilterService? conn = null, Matchmaker? mm = null)
    {
        _list = list;
        _conn = conn;
        _mm = mm;
    }

    private static double Now() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    /// <summary>[2026-12-20 players list P2P ping] Also carries <c>p2p</c>: the viewer's cab-to-cab ping to each listed player
    /// (<see cref="PlayerListP2pPing"/>), whether or not the filter note is available. Older Clients ignore the new field.</summary>
    [HttpPost("filtered")]
    [RequestSizeLimit(1024)]
    public IActionResult Post([FromBody] Ask? ask)
    {
        if (ask is null || ask.PilotId == 0) return BadRequest();
        Response.Headers.CacheControl = "no-store";
        var now = Now();
        var rows = _list.Get().Players;
        var p2p = P2p(ask.PilotId, rows, now);
        var blocked = _conn is null ? null : PlayerFilterNote.Blocked(ask.PilotId, rows, _conn, (p, t) => _mm?.SearchState(p, t), now);
        if (blocked is null)
            return p2p is null ? Ok(new { ok = true, enabled = false }) : Ok(new { ok = true, enabled = false, p2p });
        return p2p is null
            ? Ok(new { ok = true, enabled = true, blocked = blocked.Select(b => new { name = b.Name, profileKey = b.ProfileKey }) })
            : Ok(new { ok = true, enabled = true, blocked = blocked.Select(b => new { name = b.Name, profileKey = b.ProfileKey }), p2p });
    }

    /// <summary>The p2p list, or null when this server keeps no pair samples (no matchmaker).</summary>
    private List<object>? P2p(uint viewer, IReadOnlyList<PlayerListRow> rows, double now)
    {
        if (_mm is null) return null;
        var mm = _mm;
        return PlayerListP2pPing.Build(viewer, rows, (a, b) => mm.PeerRttSample(a, b, now), PlayerListP2pPing.ServerRttOf(viewer, _conn, now))
            .Select(e => e.Measured
                ? (object)new { name = e.Name, profileKey = e.ProfileKey, ms = e.Ms, measured = true, ageSeconds = e.AgeSeconds ?? 0 }
                : new { name = e.Name, profileKey = e.ProfileKey, ms = e.Ms, measured = false })
            .ToList();
    }
}
