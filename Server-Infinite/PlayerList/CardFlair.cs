using Microsoft.EntityFrameworkCore;
using ServerInfinite.Matchmaking;
using ServerInfinite.Persistence;

namespace ServerInfinite.PlayerList;

/// <summary>
/// [exvs2-lobbies 2026-11-19] The public flair a card shows on the matchmaker's player list: default suit (first
/// non-zero favorite slot), badge, solo class and grade. Master ids only. Never card / pilot ids, chip ids, access codes,
/// serials, IPs or friend lists.
/// </summary>
public sealed record CardFlair(uint FavMsId, uint BadgeId, uint ClassId, uint Grade)
{
    public static readonly CardFlair None = new(0, 0, 0, 0);

    /// <summary>Out-of-range values become 0 (blank); grade is dropped without a class.</summary>
    public CardFlair Clean()
    {
        var cls = PresenceFlair.ClassId(ClassId);
        return new(PresenceFlair.MsId(FavMsId), PresenceFlair.BadgeId(BadgeId), cls, cls > 0 ? PresenceFlair.Grade(Grade) : 0);
    }

    /// <summary>
    /// Reads the flair from the card database. The default suit is the first favorite slot (by save order) with a
    /// non-zero suit id; NOT LoadCard's mst_mobile_suit_id, which is the Triad CPU partner. Class / grade are the solo
    /// class-match record (the team record is used only when there is no solo one). Failures give <see cref="None"/>.
    /// </summary>
    public static CardFlair Read(ServerDbContext db, int cardId)
    {
        if (cardId <= 0) return None;
        try
        {
            var fav = db.FavouriteMobileSuitDbSet.AsNoTracking()
                .Where(x => x.CardId == cardId && x.MstMobileSuitId != 0)
                .OrderBy(x => x.Id).Select(x => x.MstMobileSuitId).FirstOrDefault();
            var badge = db.PlayerLevelDbSet.AsNoTracking()
                .Where(x => x.CardId == cardId).Select(x => x.BadgeId).FirstOrDefault();
            var solo = db.SoloClassMatchRecordDbSet.AsNoTracking()
                .Where(x => x.CardId == cardId).Select(x => new { x.ClassId, x.Grade }).FirstOrDefault();
            var cls = solo?.ClassId ?? 0;
            var grade = solo?.Grade ?? 0;
            if (cls == 0)
            {
                var team = db.TeamClassMatchRecordDbSet.AsNoTracking()
                    .Where(x => x.CardId == cardId).Select(x => new { x.ClassId, x.Grade }).FirstOrDefault();
                cls = team?.ClassId ?? 0;
                grade = team?.Grade ?? 0;
            }
            return new CardFlair(fav, badge, cls, grade).Clean();
        }
        catch (Exception)
        {
            return None;   // flair must never break LoadCard or presence
        }
    }
}
