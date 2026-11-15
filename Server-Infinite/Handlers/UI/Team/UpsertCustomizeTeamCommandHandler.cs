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

        var deletedIds = (updateRequest.DeletedTeamIds ?? new List<uint>()).Where(id => id != 0).ToHashSet();
        var requestedTeams = updateRequest.Teams ?? new List<WebUIInfinite.Shared.Dto.Common.Team>();

        var currentTeams = _context.TagTeamDataDbSet
            .Where(tagTeam => tagTeam.CardId == cardProfile.Id || tagTeam.TeammateCardId == cardProfile.Id)
            .ToList();

        if (requestedTeams.Count == 0)
        {
            // An empty list without explicit deletes = the Teams tab never loaded (or the card has no teams): keep
            // everything. With DeletedTeamIds the user removed the card's last team(s): delete exactly those.
            if (deletedIds.Count == 0)
            {
                return new BasicResponse
                {
                    Success = true
                };
            }

            var lastTeams = currentTeams.Where(team => deletedIds.Contains((uint)team.Id)).ToList();
            var lastOk = await DeleteTeams(cardProfile, lastTeams, cancellationToken);
            var lastRemovedIds = lastTeams.Select(t => t.Id).ToHashSet();
            foreach (var pair in cardProfile.OnlinePairs.Where(p => lastRemovedIds.Contains(p.TeamId)).ToList())
                cardProfile.OnlinePairs.Remove(pair);
            _context.SaveChanges();
            return new BasicResponse
            {
                Success = lastOk
            };
        }

        cardProfile.OnlinePairs.Clear();
        _context.SaveChanges();

        var updatedTeamIds = requestedTeams
            .Where(team => team.Id != 0)
            .Select(team => team.Id)
            .ToList();

        // Delete Logic
        var removedTeams = currentTeams
            .Where(team => !updatedTeamIds.Contains((uint)team.Id))
            .ToList();
        currentTeams.RemoveAll(team => !updatedTeamIds.Contains((uint) team.Id));
        var deletesOk = await DeleteTeams(cardProfile, removedTeams, cancellationToken);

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
            Success = deletesOk
        };
    }

    /// <summary>
    /// Remove teams locally. A cross-server team (shared code) is deleted on the matchmaker first, so the next
    /// LoadCard / Teams sync cannot re-create it; when the matchmaker refuses or is unreachable the team is kept
    /// (and false is returned) instead of silently coming back later. "Code not found" counts as deleted.
    /// </summary>
    private async Task<bool> DeleteTeams(Models.Cards.CardProfile cardProfile, List<TagTeamData> teams, CancellationToken ct)
    {
        var ok = true;
        var self = PilotId.Wire(cardProfile.Id);
        var remove = new List<TagTeamData>();
        foreach (var team in teams)
        {
            if (!string.IsNullOrEmpty(team.SharedTagCode) && _invites != null)
            {
                try
                {
                    var deleted = await _invites.DeleteAsync(team.SharedTagCode, self, ct);
                    _log.LogInformation("UpsertTeams: card {CardId} deleted cross-server team {TeamId} ({Code}) on the matchmaker: {Result}",
                        cardProfile.Id, team.Id, TagInviteStore.MaskCode(team.SharedTagCode), deleted ? "deleted" : "already gone");
                }
                catch (Exception ex)
                {
                    ok = false;
                    _log.LogWarning("UpsertTeams: card {CardId} could not delete cross-server team {TeamId} ({Code}) on the matchmaker, keeping it: {Error}",
                        cardProfile.Id, team.Id, TagInviteStore.MaskCode(team.SharedTagCode), ex.Message);
                    continue;
                }
            }
            remove.Add(team);
        }
        _context.TagTeamDataDbSet.RemoveRange(remove);
        _context.SaveChanges();
        return ok;
    }
}
