using nue.protocol.exvs;
using ServerInfinite.Common.TagInvites;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Config;
using ServerInfinite.Persistence;
using ServerInfinite.Handlers.UI.Team;
using ServerInfinite.Strategy.Team;

namespace ServerInfinite.Commands.LoadCard.MobileUser;

/// <summary>
/// [exvs2-lobbies / EXPERIMENTAL] LoadCard.MobileUserGroup.tag_teams (36): the list the online-tag (オンラインタッグ)
/// menu most likely shows (partner-invites.md 4). Upstream never filled it, so online tag had nobody to pick.
/// Also registers this card's shared tag codes with the matchmaker so world-5 pairing can key on the code.
/// </summary>
public class OnlineTagTeamsCommand : ILoadCardMobileUserCommand
{
    private readonly ServerDbContext _context;
    private readonly OnlineTagConfigurations _cfg;
    private readonly ILogger? _logger;
    private readonly ITagInviteClient? _invites;

    public OnlineTagTeamsCommand(ServerDbContext context, OnlineTagConfigurations cfg, ILogger? logger = null,
        ITagInviteClient? invites = null)
    {
        _context = context;
        _cfg = cfg;
        _logger = logger;
        _invites = invites;
    }

    public void Fill(CardProfile cardProfile, Response.LoadCard.MobileUserGroup mobileUserGroup)
    {
        if (!_cfg.SendTagTeams) return;
        var own = OnlineTagTeamList.WirePilotId(cardProfile.Id);
        if (_invites != null)
        {
            try
            {
                var list = _invites.ForPilotAsync(own).GetAwaiter().GetResult();
                foreach (var inv in list.Where(i => i.Joined))
                    CrossServerTeamSupport.Upsert(_context, cardProfile, inv, _cfg.MaxTeams);
                _context.SaveChanges();
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "LoadCard online tag: could not pull cross-server team settings for wire {Wire}", own);
            }
        }
        var teams = OnlineTagTeamList.Build(_context, cardProfile, _cfg);
        mobileUserGroup.TagTeams.AddRange(teams);
        _logger?.LogInformation("LoadCard online tag: CardId={CardId} wire={Wire} tag_teams={Count} tag_status={Status} [{Teams}]",
            cardProfile.Id, own, teams.Count, _cfg.TagStatus,
            string.Join(", ", teams.Select(t => $"team {t.Id} partner {t.PartnerId} key {Math.Min(own, t.PartnerId)}")));

        if (_invites is null) return;
        try
        {
            var codes = OnlineTagTeamList.SharedCodes(_context, cardProfile);
            if (codes.Length > 0)
                _invites.RegisterSearchAsync(own, codes).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "LoadCard online tag: failed to register shared tag codes for wire {Wire}", own);
        }
    }
}
