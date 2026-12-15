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

    [HttpPost("filtered")]
    [RequestSizeLimit(1024)]
    public IActionResult Post([FromBody] Ask? ask)
    {
        if (ask is null || ask.PilotId == 0) return BadRequest();
        Response.Headers.CacheControl = "no-store";
        if (_conn is null) return Ok(new { ok = true, enabled = false });
        var now = Now();
        var blocked = PlayerFilterNote.Blocked(ask.PilotId, _list.Get().Players, _conn, (p, t) => _mm?.SearchState(p, t), now);
        if (blocked is null) return Ok(new { ok = true, enabled = false });
        return Ok(new { ok = true, enabled = true, blocked = blocked.Select(b => new { name = b.Name, profileKey = b.ProfileKey }) });
    }
}
