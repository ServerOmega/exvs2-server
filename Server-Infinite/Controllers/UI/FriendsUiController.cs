using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Handlers.UI.Friends;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Controllers.UI;

/// <summary>
/// [exvs2-lobbies 2026-11-15] Friends page API (card server WebUI). Every call is a POST with the card's access code
/// and chip id in the JSON body, so card secrets never appear in URLs or the request log. Lists are paged on the
/// matchmaker (?tab, q, sort, dir, page, pageSize are body fields here and query parameters on /tag/friends).
/// </summary>
[ApiController]
[Route("ui/friends")]
public class FriendsUiController : BaseController<FriendsUiController>
{
    private readonly FriendsUiService _svc;

    public FriendsUiController(FriendsUiService svc) => _svc = svc;

    [HttpPost("list")]
    public async Task<ActionResult<FriendsListResponse>> List([FromBody] FriendsListRequest r, CancellationToken ct) =>
        _svc.Enabled ? await _svc.List(r, ct) : NotFound();

    [HttpPost("request")]
    public async Task<ActionResult<FriendsActionResponse>> SendRequest([FromBody] FriendsTargetRequest r, CancellationToken ct) =>
        _svc.Enabled ? await _svc.Request(r, ct) : NotFound();

    [HttpPost("blockId")]
    public async Task<ActionResult<FriendsActionResponse>> BlockId([FromBody] FriendsTargetRequest r, CancellationToken ct) =>
        _svc.Enabled ? await _svc.BlockOne(r, ct) : NotFound();

    [HttpPost("accept")]
    public async Task<ActionResult<FriendsActionResponse>> Accept([FromBody] FriendsBulkRequest r, CancellationToken ct) =>
        _svc.Enabled ? await _svc.Accept(r, ct) : NotFound();

    [HttpPost("decline")]
    public async Task<ActionResult<FriendsActionResponse>> Decline([FromBody] FriendsBulkRequest r, CancellationToken ct) =>
        _svc.Enabled ? await _svc.Decline(r, ct) : NotFound();

    [HttpPost("remove")]
    public async Task<ActionResult<FriendsActionResponse>> Remove([FromBody] FriendsBulkRequest r, CancellationToken ct) =>
        _svc.Enabled ? await _svc.Remove(r, ct) : NotFound();

    [HttpPost("block")]
    public async Task<ActionResult<FriendsActionResponse>> Block([FromBody] FriendsBulkRequest r, CancellationToken ct) =>
        _svc.Enabled ? await _svc.Block(r, ct) : NotFound();

    [HttpPost("unblock")]
    public async Task<ActionResult<FriendsActionResponse>> Unblock([FromBody] FriendsBulkRequest r, CancellationToken ct) =>
        _svc.Enabled ? await _svc.Unblock(r, ct) : NotFound();
}
