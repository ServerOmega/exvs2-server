using nue.protocol.exvs;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Config;
using ServerInfinite.Persistence;

namespace ServerInfinite.Strategy.Team;

/// <summary>
/// [exvs2-lobbies / EXPERIMENTAL] The online-tag list of one card (analysis/partner-invites.md 6 Step A + C):
/// every tag team the card leads or is the partner of, with partner_id = the partner's wire pilot id
/// (ServerId * 1_000_000 + local card id, or the stored RemotePartnerPilotId for a cross-server partner).
/// The cabinet builds the MMS world-5 pair key as min(own pilot id, partner_id) and makes the lower id
/// the leader, so both sides must see each other's real wire pilot id here.
/// </summary>
public static class OnlineTagTeamList
{
    public static uint WirePilotId(int cardId) => PilotId.Wire(cardId);

    public static List<TagTeamGroup> Build(ServerDbContext context, CardProfile cardProfile, OnlineTagConfigurations cfg)
    {
        var items = new List<(Models.Cards.Team.TagTeamData Team, uint PartnerWire, int LocalPartner, string? RemoteName, string? Code)>();

        foreach (var t in context.TagTeamDataDbSet.Where(x => x.CardId == cardProfile.Id).ToList())
        {
            if (t.RemotePartnerPilotId != 0)
                items.Add((t, t.RemotePartnerPilotId, 0, t.RemotePartnerName, t.SharedTagCode));
            else if (t.TeammateCardId != 0 && t.TeammateCardId != (uint)cardProfile.Id)
                items.Add((t, WirePilotId((int)t.TeammateCardId), (int)t.TeammateCardId, null, t.SharedTagCode));
        }

        foreach (var t in context.TagTeamDataDbSet.Where(x => x.TeammateCardId == (uint)cardProfile.Id).ToList())
        {
            if (t.CardId == cardProfile.Id) continue;
            items.Add((t, WirePilotId(t.CardId), t.CardId, null, t.SharedTagCode));
        }

        return items
            .Where(x => x.PartnerWire != 0 && x.PartnerWire != WirePilotId(cardProfile.Id))
            .GroupBy(x => x.Team.Id).Select(g => g.First())
            .OrderBy(x => x.Team.Id)
            .Take(Math.Max(0, cfg.MaxTeams))
            .Select(x =>
            {
                var g = TagTeamGroupBuilder.Build(context, x.Team, x.LocalPartner, cfg.TagStatus,
                    partnerWireId: x.PartnerWire, remoteName: x.RemoteName);
                g.PartnerId = x.PartnerWire;
                g.GroupTagPoint = (uint)Math.Max(0, x.Team.OnlineRankPoint);
                return g;
            })
            .ToList();
    }

    /// <summary>Shared tag codes this card should register with the matchmaker before a world-5 search.</summary>
    public static string[] SharedCodes(ServerDbContext context, CardProfile cardProfile) =>
        context.TagTeamDataDbSet
            .Where(x => x.CardId == cardProfile.Id || x.TeammateCardId == (uint)cardProfile.Id)
            .AsEnumerable()
            .Select(x => x.SharedTagCode)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(Matchmaking.TagInviteStore.Normalize)
            .Distinct()
            .ToArray();
}
