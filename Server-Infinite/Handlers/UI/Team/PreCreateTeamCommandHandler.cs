using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ServerInfinite.Models.Cards.Team;
using ServerInfinite.Models.Config;
using ServerInfinite.Persistence;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;
using WebUIInfinite.Shared.Exception;

namespace ServerInfinite.Handlers.UI.Team;

public record PreCreateTeamCommand(PreCreateTeamRequest Request) : IRequest<PreCreateTeamResponse>;

/// <summary>
/// Creates a tag team = the online-tag "invite" (exvs2-lobbies, analysis/partner-invites.md 6 Step A): player A enters
/// partner B's user id + B's invitation code in the WebUI. exvs2-lobbies changes: the code is checked HERE (upstream only
/// checked it in a separate call, so any card id could be added as a partner), no team with yourself, both cards'
/// 20-team limit, and (OnlineTag.OneTimeInviteCode) B gets a new code once it has been used.
/// Failures answer Success = false, NewTeamId = 0 (the WebUI then shows "invalid player").
/// </summary>
public class PreCreateTeamCommandHandler : IRequestHandler<PreCreateTeamCommand, PreCreateTeamResponse>
{
    public const int MaxTeamsPerCard = 20;

    private readonly ServerDbContext _context;
    private readonly OnlineTagConfigurations _cfg;
    private readonly ILogger<PreCreateTeamCommandHandler>? _logger;

    public PreCreateTeamCommandHandler(ServerDbContext context, IOptions<CardServerConfig>? options = null,
        ILogger<PreCreateTeamCommandHandler>? logger = null)
    {
        _context = context;
        _cfg = options?.Value.OnlineTag ?? new OnlineTagConfigurations();
        _logger = logger;
    }

    private static Task<PreCreateTeamResponse> Fail() =>
        Task.FromResult(new PreCreateTeamResponse { Success = false, NewTeamId = 0 });

    public Task<PreCreateTeamResponse> Handle(PreCreateTeamCommand request, CancellationToken cancellationToken)
    {
        var req = request.Request;

        var cardProfile = _context.CardProfiles
            .Include(x => x.TagTeamDatas)
            .FirstOrDefault(x => x.AccessCode == req.AccessCode && x.ChipId == req.ChipId);

        if (cardProfile == null)
        {
            throw new InvalidCardDataException("Card Profile is invalid");
        }

        var cardId = cardProfile.Id;
        var partnerId = ServerInfinite.Matchmaking.PilotId.LocalCardIdFromInput(req.PartnerCardId);   // user id or pilot id
        if (partnerId == 0 || partnerId == cardId || string.IsNullOrEmpty(req.PartnerToken))
        {
            return Fail();
        }

        var partner = _context.CardProfiles
            .FirstOrDefault(x => x.Id == partnerId && x.IsNewCard == false && x.DistinctTeamFormationToken != "");
        if (partner == null || partner.DistinctTeamFormationToken != req.PartnerToken)
        {
            _logger?.LogInformation("Tag team invite refused: CardId={CardId} partner={PartnerId} (unknown partner or wrong code)", cardId, partnerId);
            return Fail();
        }

        int Teams(int id) => _context.TagTeamDataDbSet.Count(t => t.CardId == id || t.TeammateCardId == (uint)id);
        if (Teams(cardId) >= MaxTeamsPerCard || Teams(partnerId) >= MaxTeamsPerCard)
        {
            return Fail();
        }

        var existingTeam = _context.TagTeamDataDbSet.FirstOrDefault(team =>
            (team.CardId == cardId && team.TeammateCardId == (uint)partnerId) ||
            (team.CardId == partnerId && team.TeammateCardId == (uint)cardId));
        if (existingTeam is not null)
        {
            return Fail();
        }

        var newTeam = new TagTeamData
        {
            CardId = cardProfile.Id,
            TeammateCardId = (uint)partnerId,
            TeamName = "EXTREME TEAM",
            OnlineRankPoint = 0,
            BackgroundPartsId = 0,
            EffectId = 0,
            EmblemId = 0,
            SkillPoint = 0,
            SkillPointBoost = 0,
            BgmId = 0,
            NameColorId = 0
        };

        cardProfile.TagTeamDatas.Add(newTeam);
        if (_cfg.OneTimeInviteCode)
        {
            partner.DistinctTeamFormationToken = Guid.NewGuid().ToString("n").Substring(0, 16);
        }

        _context.SaveChanges();
        _logger?.LogInformation("Tag team created: team {TeamId} = card {CardId} + partner {PartnerId} (online-tag pair key {Key})",
            newTeam.Id, cardId, partnerId, Math.Min(cardId, partnerId));

        return Task.FromResult(new PreCreateTeamResponse
        {
            Success = true,
            NewTeamId = (uint)newTeam.Id,
        });
    }
}
