using MediatR;
using Microsoft.EntityFrameworkCore;
using ServerInfinite.Persistence;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Handlers.UI.Card;

public record PostCardAuthorizationCommand(CardAuthorizationRequest Request) : IRequest<CardAuthorizationResponse>;

public class PostCardAuthorizationCommandHandler : IRequestHandler<PostCardAuthorizationCommand, CardAuthorizationResponse>
{
    readonly ILogger _logger;
    readonly ServerDbContext _context;

    public PostCardAuthorizationCommandHandler(ILogger<PostCardAuthorizationCommandHandler> logger, ServerDbContext context)
    {
        _logger = logger;
        _context = context;
    }

    public async Task<CardAuthorizationResponse> Handle(PostCardAuthorizationCommand request, CancellationToken cancellationToken)
    {
        // security hardening 2026-11-15: the card list no longer exposes chip ids, so the card is found by its id;
        // a chip id, when sent, must still match. The chip id is returned only after the access code matched.
        var req = request.Request;
        // fix2 2026-11-15: CardId 0 + chip id = the WebUI re-checking a saved login (stale tab / reload) by chip id.
        var cardProfile = req.CardId == 0 && !string.IsNullOrEmpty(req.ChipId)
            ? await _context.CardProfiles.Where(x => !x.IsNewCard)
                .FirstOrDefaultAsync(x => x.ChipId == req.ChipId, cancellationToken)
            : await _context.CardProfiles.Where(x => !x.IsNewCard)
                .FirstOrDefaultAsync(x => x.Id == req.CardId, cancellationToken);

        if (cardProfile is not null &&
            (string.IsNullOrEmpty(req.ChipId) || req.ChipId == cardProfile.ChipId) &&
            ServerInfinite.Lobbies.NetworkAccess.SecretEquals(cardProfile.AccessCode, req.AccessCode ?? ""))
            return new CardAuthorizationResponse { Success = true, ChipId = cardProfile.ChipId };

        _logger.LogWarning("WebUI card authorization failed for card {CardId}", req.CardId);
        return new CardAuthorizationResponse { Success = false };
    }
}
