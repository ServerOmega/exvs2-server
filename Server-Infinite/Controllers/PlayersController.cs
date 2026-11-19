using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Controllers;

/// <summary>
/// [exvs2-lobbies 2026-11-18] Public read-only player list: GET /players. Reachable from the internet under
/// Security.AccessMode = PublicMatchmaker when PlayerList.PublicPlayerList is on (exact path only), rate-limited
/// per source IP and cached. Hidden players are omitted. The body never has identifiers or addresses.
/// </summary>
[ApiController]
[Route("players")]
public class PlayersController : ControllerBase
{
    private readonly PlayerListStatus _list;
    private readonly PlayerListConfigurations _cfg;

    public PlayersController(PlayerListStatus list, IOptions<CardServerConfig> options)
    {
        _list = list;
        _cfg = options.Value.PlayerList;
    }

    [HttpGet]
    public IActionResult Get()
    {
        if (!_cfg.PublicPlayerList) return NotFound();
        var reply = _list.Get();
        Response.Headers.CacheControl = $"public, max-age={Math.Max(0, reply.CacheSeconds)}";
        return Ok(reply);
    }
}
