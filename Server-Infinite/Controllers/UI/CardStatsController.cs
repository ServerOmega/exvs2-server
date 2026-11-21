using MediatR;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Handlers.UI.Stats;
using WebUIInfinite.Shared.Dto.Stats;

namespace ServerInfinite.Controllers.UI;

/// <summary>
/// exvs2-lobbies 2026-11-16: View Card -> Stats. Read-only; the access code + chip id pair must match one card,
/// exactly like ui/battle-history.
/// </summary>
[ApiController]
[Route("ui/card-stats")]
public class CardStatsController(IMediator mediator) : BaseController<CardStatsController>
{
    [HttpGet("get-card-stats/{accessCode}/{chipId}")]
    [Produces("application/json")]
    public async Task<ActionResult<CardStatsDto>> GetCardStats(string accessCode, string chipId)
    {
        return await mediator.Send(new GetCardStatsCommand(accessCode, chipId));
    }
}
