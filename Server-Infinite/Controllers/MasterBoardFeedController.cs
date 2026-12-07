using Exvs2.Master.Protocol;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Matchmaking;

namespace ServerInfinite.Controllers;

/// <summary>[exvs2-lobbies 2026-12-06 combined board] GET /fed/v1/board (signed by a master this server publishes to; see
/// <see cref="MasterBoardFeed"/>). The same Leaderboard.ShareWithMasters switch that publishes it opens it to the internet in
/// PublicMatchmaker mode (NetworkAccess.IsBoardFeedPath).</summary>
[ApiController]
public class MasterBoardFeedController : ControllerBase
{
    private readonly MasterBoardFeed _feed;
    public MasterBoardFeedController(MasterBoardFeed feed) => _feed = feed;

    [HttpGet("fed/v1/board")]
    public IActionResult Board([FromQuery] string? board)
    {
        string? H(string name) => Request.Headers.TryGetValue(name, out var v) ? v.ToString() : null;
        var r = _feed.Handle(board, H(MasterSigning.HeaderServer), H(MasterSigning.HeaderTimestamp), H(MasterSigning.HeaderNonce), H(MasterSigning.HeaderSignature));
        Response.Headers.CacheControl = "no-store";
        return new ContentResult { StatusCode = r.Status, Content = r.Body, ContentType = "application/json" };
    }
}
