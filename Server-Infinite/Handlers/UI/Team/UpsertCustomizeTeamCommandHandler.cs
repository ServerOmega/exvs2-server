using MediatR;
using Microsoft.EntityFrameworkCore;
using ServerInfinite.Common.TagInvites;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Cards.Team;
using ServerInfinite.Persistence;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;
using WebUIInfinite.Shared.Exception;

namespace ServerInfinite.Handlers.UI.Team;

public record UpsertCustomizeTeamCommand(UpsertTeamsRequest Request) : IRequest<BasicResponse>;

public class UpsertCustomizeTeamCommandHandler : IRequestHandler<UpsertCustomizeTeamCommand, BasicResponse>
{
    private readonly ServerDbContext _context;
    private readonly ITagInviteClient? _invites;
    private readonly ILogger<UpsertCustomizeTeamCommandHandler> _log;

    public UpsertCustomizeTeamCommandHandler(ServerDbContext context,
        ILogger<UpsertCustomizeTeamCommandHandler> log,
        ITagInviteClient? invites = null)
    {
        _context = context;
        _log = log;
        _invites = invites;
    }

    public async Task<BasicResponse> Handle(UpsertCustomizeTeamCommand request, CancellationToken cancellationToken)
    {
        var updateRequest = request.Request;

        var cardProfile = _context.CardProfiles
            .Include(x => x.OnlinePairs)
            .FirstOrDefault(x => x.AccessCode == updateRequest.AccessCode && x.ChipId == updateRequest.ChipId);

        if (cardProfile == null)
        {
            throw new InvalidCardDataException("Card Profile is invalid");
        }

        if (updateRequest.Teams.Count == 0)
        {
            return new BasicResponse
            {
                Success = true
            };
        }

        cardProfile.OnlinePairs.Clear();
        _context.SaveChanges();

        var requestedTeams = updateRequest.Teams;
        var updatedTeamIds = updateRequest.Teams
            .Where(team => team.Id != 0)
            .Select(team => team.Id)
            .ToList();

        var currentTeams = _context.TagTeamDataDbSet
            .Where(tagTeam => tagTeam.CardId == cardProfile.Id || tagTeam.TeammateCardId == cardProfile.Id)
            .ToList();

        // Delete Logic
        var removedTeams = currentTeams
            .Where(team => !updatedTeamIds.Contains((uint)team.Id))
            .ToList();
        currentTeams.RemoveAll(team => !updatedTeamIds.Contains((uint) team.Id));
        _context.TagTeamDataDbSet.RemoveRange(removedTeams);
        _context.SaveChanges();

        // Update Logic
        requestedTeams.ForEach(team =>
        {
            if (team.Id == 0)
            {
                return;
            }

            var updateTeam = currentTeams.FirstOrDefault(innerTeam => innerTeam.Id == team.Id);

            if (updateTeam is null)
            {
                return;
            }

            updateTeam.TeamName = team.Name;
            updateTeam.BackgroundPartsId = team.BackgroundPartsId;
            updateTeam.EmblemId = team.EmblemId;
            updateTeam.EffectId = team.EffectId;
            updateTeam.NameColorId = team.NameColorId;
            updateTeam.BgmId = team.BgmId;

            if (team.OnlineTag)
            {
                cardProfile.OnlinePairs.Add(new OnlinePair()
                {
                    TeamId = (int) team.Id
                });
            }
        });

        _context.SaveChanges();

        if (_invites != null)
        {
            var self = PilotId.Wire(cardProfile.Id);
            foreach (var team in currentTeams.Where(t => !string.IsNullOrEmpty(t.SharedTagCode) && updatedTeamIds.Contains((uint)t.Id)))
            {
                try
                {
                    var saved = await _invites.UpdateSettingsAsync(team.SharedTagCode, self, new TagTeamSettings
                    {
                        TeamName = team.TeamName,
                        BackgroundPartsId = team.BackgroundPartsId,
                        EffectId = team.EffectId,
                        EmblemId = team.EmblemId,
                        BgmId = team.BgmId,
                        NameColorId = team.NameColorId,
                    }, cancellationToken);
                    if (saved.Settings != null)
                        team.SettingsUpdatedUtc = saved.Settings.UpdatedUtc;
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "UpsertTeams: could not push settings for card {CardId}", cardProfile.Id);
                }
            }
            _context.SaveChanges();
        }

        return new BasicResponse
        {
            Success = true
        };
    }
}
