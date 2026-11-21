using MediatR;
using ServerInfinite.Common.Utils;
using ServerInfinite.Dtos.Request;
using ServerInfinite.Models.Cards;
using ServerInfinite.Persistence;
using WebUIInfinite.Shared.Dto.Response;
using WebUIInfinite.Shared.Models;

namespace ServerInfinite.Handlers.UI.Card;

public record GetAllBareboneCardCommand(GetAllBareboneCardRequest Request) : IRequest<PaginatedList<BareboneCardProfile>>;

public class GetAllBareboneCardCommandHandler : IRequestHandler<GetAllBareboneCardCommand, PaginatedList<BareboneCardProfile>>
{
    private readonly ILogger<GetAllBareboneCardCommandHandler> _logger;
    private readonly ServerDbContext _context;

    public GetAllBareboneCardCommandHandler(ILogger<GetAllBareboneCardCommandHandler> logger, ServerDbContext context)
    {
        _logger = logger;
        _context = context;
    }

    public async Task<PaginatedList<BareboneCardProfile>> Handle(GetAllBareboneCardCommand request, CancellationToken cancellationToken)
    {
        var getAllRequest = request.Request;
        var searchKeyword = getAllRequest.SearchKeyword;
        
        var cardProfileQuery = _context.CardProfiles
            .Where(x => !x.IsNewCard);

        if (!string.IsNullOrEmpty(searchKeyword))
        {
            // security hardening 2026-11-15: chip ids are matched only in full (no substring oracle that would let
            // anyone on the network reconstruct them); player names still match partially.
            var keyword = searchKeyword.Trim().ToLower();
            cardProfileQuery = cardProfileQuery
                .Where(
                    x => x.ChipId.ToLower() == keyword ||
                         x.UserName.ToLower().Contains(keyword));
        }

        var cardProfiles = await cardProfileQuery.ToPaginatedListAsync(
            getAllRequest.Page,
            getAllRequest.PageSize,
            x => x.Id,
            cancellationToken);

        var mappedCards = cardProfiles.Data
            .Select(ToBareboneCardProfile())
            .ToList();

        return new PaginatedList<BareboneCardProfile>(
            mappedCards,
            cardProfiles.TotalCount,
            getAllRequest.Page,
            getAllRequest.PageSize);
    }

    public static string MaskChipId(string? chipId)
    {
        var c = chipId ?? "";
        if (c.Length <= 4) return new string('*', c.Length);
        return new string('*', c.Length - 4) + c[^4..];
    }

    private Func<CardProfile, BareboneCardProfile> ToBareboneCardProfile()
    {
        return cardProfile => new BareboneCardProfile
        {
            CardId = cardProfile.Id,
            // security hardening 2026-11-15: the list never carries the chip id (half of the WebUI credential and
            // the card's identity on a cabinet); the dialog gets it from /ui/card/authorize after the access code.
            ChipId = string.Empty,
            ChipIdHint = MaskChipId(cardProfile.ChipId),
            UserName = cardProfile.UserName
        };
    }
}