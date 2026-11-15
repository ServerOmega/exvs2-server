using ServerInfinite.Common.TagInvites;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Cards.Team;
using ServerInfinite.Persistence;

namespace ServerInfinite.Handlers.UI.Team;

/// <summary>Creates or refreshes a local TagTeamData row for a joined cross-server invite.</summary>
internal static class CrossServerTeamSupport
{
    public const string DefaultTeamName = "EXTREME TEAM";

    public static uint PartnerWire(TagInvite inv, uint selfWire) =>
        inv.CreatorPilotId == selfWire ? inv.PartnerPilotId : inv.CreatorPilotId;

    public static string PartnerName(TagInvite inv, uint selfWire) =>
        inv.CreatorPilotId == selfWire ? inv.PartnerName : inv.CreatorName;

    /// <summary>
    /// One tag-team sync with the shared matchmaker (card insert / LoadCard and the WebUI Teams tab): report the
    /// card's current player name first (rename fix 2026-11-15; failures are logged and do not stop the sync),
    /// then pull this pilot's joined invites and create / refresh the local rows. Saves the context.
    /// </summary>
    public static async Task SyncAsync(ServerDbContext context, CardProfile card, ITagInviteClient invites, int maxTeams,
        ILogger? log, CancellationToken ct = default)
    {
        var self = PilotId.Wire(card.Id);
        try
        {
            if (!string.IsNullOrWhiteSpace(card.UserName))
                await invites.UpdateNameAsync(self, card.UserName, ct);
        }
        catch (Exception ex)
        {
            log?.LogWarning("Online tag: could not report the current player name for wire {Wire}: {Error}", self, ex.Message);
        }
        var list = await invites.ForPilotAsync(self, ct);
        foreach (var inv in list.Where(i => i.Joined))
            Upsert(context, card, inv, maxTeams);
        context.SaveChanges();
    }

    public static TagTeamData? Upsert(ServerDbContext context, CardProfile card, TagInvite inv, int maxTeams)
    {
        if (!inv.Joined) return null;
        var self = PilotId.Wire(card.Id);
        var partner = PartnerWire(inv, self);
        if (partner == 0 || partner == self) return null;
        var code = TagInviteStore.Normalize(inv.Code);

        var existing = context.TagTeamDataDbSet.FirstOrDefault(t =>
            t.CardId == card.Id && t.SharedTagCode == code);
        if (existing != null)
        {
            existing.RemotePartnerPilotId = partner;
            var name = PartnerName(inv, self);
            if (!string.IsNullOrEmpty(name)) existing.RemotePartnerName = name;
            ApplySettingsIfNewer(existing, inv.Settings);
            return existing;
        }

        var count = context.TagTeamDataDbSet.Count(t => t.CardId == card.Id || t.TeammateCardId == (uint)card.Id);
        if (count >= Math.Max(0, maxTeams)) return null;

        var team = new TagTeamData
        {
            CardId = card.Id,
            TeamName = DefaultTeamName,
            TeammateCardId = 0,
            RemotePartnerPilotId = partner,
            RemotePartnerName = PartnerName(inv, self) ?? "",
            SharedTagCode = code,
        };
        ApplySettingsIfNewer(team, inv.Settings);
        context.TagTeamDataDbSet.Add(team);
        return team;
    }

    /// <summary>
    /// Apply shared cosmetics from /tag when the store's timestamp is newer than the last
    /// payload this card server applied (or when none has been applied yet).
    /// </summary>
    public static bool ApplySettingsIfNewer(TagTeamData team, TagTeamSettings? settings)
    {
        if (settings is null) return false;
        if (!settings.IsNewerThan(team.SettingsUpdatedUtc)) return false;
        var name = (settings.TeamName ?? "").Trim();
        if (name.Length == 0) name = DefaultTeamName;
        team.TeamName = name;
        team.BackgroundPartsId = settings.BackgroundPartsId;
        team.EffectId = settings.EffectId;
        team.EmblemId = settings.EmblemId;
        team.BgmId = settings.BgmId;
        team.NameColorId = settings.NameColorId;
        team.SettingsUpdatedUtc = settings.UpdatedUtc;
        team.UpdateTime = DateTime.Now;
        return true;
    }
}
