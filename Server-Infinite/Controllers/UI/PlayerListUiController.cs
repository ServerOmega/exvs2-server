using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ServerInfinite.Persistence;
using ServerInfinite.PlayerList;
using WebUIInfinite.Shared.Dto.PlayerList;

namespace ServerInfinite.Controllers.UI;

/// <summary>
/// [exvs2-lobbies 2026-11-18] Per-card "hide me from the player list" switch. Only the card's owner can change it
/// (access code + chip id in the POST body, never in URLs or the request log). Separate from the leaderboard switch.
/// </summary>
[ApiController]
[Route("ui/playerlist")]
public class PlayerListUiController : BaseController<PlayerListUiController>
{
    private readonly PlayerListIdentity _identity;
    private readonly ServerDbContext _db;
    private readonly PresenceSender? _sender;

    public PlayerListUiController(PlayerListIdentity identity, ServerDbContext db, PresenceSender? sender = null)
    {
        _identity = identity;
        _db = db;
        _sender = sender;
    }

    [HttpPost("visibility")]
    public async Task<ActionResult<PlayerListVisibilityResponse>> Visibility([FromBody] PlayerListVisibilityRequest r, CancellationToken ct)
    {
        var id = await CardId(r, ct);
        if (id == null) return new PlayerListVisibilityResponse { Success = false, Message = "Card Profile is invalid" };
        return new PlayerListVisibilityResponse { Success = true, Hidden = _identity.IsHidden(id.Value) };
    }

    [HttpPost("setVisibility")]
    public async Task<ActionResult<PlayerListVisibilityResponse>> SetVisibility([FromBody] PlayerListVisibilityRequest r, CancellationToken ct)
    {
        var id = await CardId(r, ct);
        if (id == null) return new PlayerListVisibilityResponse { Success = false, Message = "Card Profile is invalid" };
        _identity.SetHidden(id.Value, r.Hidden);
        var name = await _db.CardProfiles.AsNoTracking().Where(x => x.Id == id.Value).Select(x => x.UserName).FirstOrDefaultAsync(ct);
        _sender?.Note(id.Value, name);
        Logger.LogInformation("PLAYERLIST card {CardId} {State} on the public player list", id.Value, r.Hidden ? "hidden" : "shown");
        return new PlayerListVisibilityResponse { Success = true, Hidden = _identity.IsHidden(id.Value) };
    }

    private async Task<int?> CardId(PlayerListVisibilityRequest r, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(r?.AccessCode) || string.IsNullOrEmpty(r.ChipId)) return null;
        return await _db.CardProfiles.AsNoTracking()
            .Where(x => x.AccessCode == r.AccessCode && x.ChipId == r.ChipId)
            .Select(x => (int?)x.Id)
            .FirstOrDefaultAsync(ct);
    }
}
