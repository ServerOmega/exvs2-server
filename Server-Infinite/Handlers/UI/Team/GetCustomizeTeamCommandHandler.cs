using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ServerInfinite.Common.TagInvites;
using ServerInfinite.Mapper.Card.Team;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.Persistence;
using WebUIInfinite.Shared.Dto.Response;
using WebUIInfinite.Shared.Exception;

namespace ServerInfinite.Handlers.UI.Team;

public record GetCustomizeTeamCommand(string AccessCode, string ChipId) : IRequest<TeamResponse>;

public class GetCustomizeTeamCommandHandler : IRequestHandler<GetCustomizeTeamCommand, TeamResponse>
{
    private readonly ServerDbContext _context;
    private readonly ITagInviteClient? _invites;
    private readonly ILogger<GetCustomizeTeamCommandHandler> _log;
    private readonly OnlineTagConfigurations _cfg;

    public GetCustomizeTeamCommandHandler(ServerDbContext context, ILogger<GetCustomizeTeamCommandHandler> log,
        ITagInviteClient? invites = null, IOptions<CardServerConfig>? options = null)
    {
        _context = context;
        _log = log;
        _invites = invites;
        _cfg = options?.Value.OnlineTag ?? new OnlineTagConfigurations();
    }

    public async Task<TeamResponse> Handle(GetCustomizeTeamCommand request, CancellationToken cancellationToken)
    {
        var cardProfile = _context.CardProfiles
            .Include(x => x.TagTeamDatas)
            .Include(x => x.OnlinePairs)
            .FirstOrDefault(x => x.AccessCode == request.AccessCode && x.ChipId == request.ChipId);

        if (cardProfile == null)
        {
            throw new InvalidCardDataException("Card Profile is invalid");
        }

        if (_invites != null)
        {
            try
            {
                var list = await _invites.ForPilotAsync(PilotId.Wire(cardProfile.Id), cancellationToken);
                foreach (var inv in list.Where(i => i.Joined))
                    CrossServerTeamSupport.Upsert(_context, cardProfile, inv, _cfg.MaxTeams);
                _context.SaveChanges();
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "GetTeams: could not sync cross-server invites for card {CardId}", cardProfile.Id);
            }
        }

        var finalTeamList = new List<WebUIInfinite.Shared.Dto.Common.Team>();

        foreach (var team in cardProfile.TagTeamDatas.ToList())
        {
            if (team.RemotePartnerPilotId != 0)
            {
                var teamDto = team.ToTeam();
                teamDto.PartnerId = 0;
                teamDto.PartnerPilotId = team.RemotePartnerPilotId;
                teamDto.PartnerName = team.RemotePartnerName ?? "";
                teamDto.IsRemote = true;
                teamDto.SharedTagCode = team.SharedTagCode ?? "";
                teamDto.OnlineTag = true;
                finalTeamList.Add(teamDto);
                continue;
            }

            var partner = _context.CardProfiles
                .FirstOrDefault(x => x.Id == (int)team.TeammateCardId);

            if (partner is null)
            {
                continue;
            }

            var dto = team.ToTeam();
            dto.PartnerId = team.TeammateCardId;
            dto.PartnerPilotId = PilotId.Wire(partner.Id);
            dto.PartnerName = partner.UserName;
            dto.OnlineTag = cardProfile.OnlinePairs.Any(p => p.TeamId == team.Id);
            finalTeamList.Add(dto);
        }

        var oppositeTeams = _context.TagTeamDataDbSet
            .Where(team => team.TeammateCardId == cardProfile.Id)
            .ToList();

        foreach (var team in oppositeTeams)
        {
            var partner = _context.CardProfiles
                .FirstOrDefault(x => x.Id == team.CardId);

            if (partner is null)
            {
                continue;
            }

            var teamDto = team.ToTeam();
            teamDto.PartnerId = (uint)team.CardId;
            teamDto.PartnerPilotId = PilotId.Wire(partner.Id);
            teamDto.PartnerName = partner.UserName;
            teamDto.OnlineTag = cardProfile.OnlinePairs.Any(p => p.TeamId == team.Id);
            finalTeamList.Add(teamDto);
        }

        return new TeamResponse
        {
            DistinctTeamFormationToken = cardProfile.DistinctTeamFormationToken,
            YourPilotId = PilotId.Wire(cardProfile.Id),
            Teams = finalTeamList
        };
    }
}
