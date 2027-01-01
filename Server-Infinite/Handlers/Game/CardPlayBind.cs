using System.Collections.Concurrent;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Cards;
using ServerInfinite.Persistence;

namespace ServerInfinite.Handlers.Game;

/// <summary>
/// Remembers which card a cabinet last loaded, so later game calls that do not carry a session
/// (RegisterOption, RegisterRoom, LoadMeetingCard) can be bound to that cabinet.
/// </summary>
public sealed class CardPlayBind
{
    private readonly ConcurrentDictionary<string, Entry> _byPcb = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, Entry> _byCard = new();

    private sealed record Entry(int CardId, uint WirePilot, string SessionId, DateTime At);

    public void Note(string? pcbSerial, CardProfile card)
    {
        if (card is null) return;
        var entry = new Entry(card.Id, PilotId.Wire(card.Id), card.SessionId ?? "", DateTime.UtcNow);
        _byCard[card.Id] = entry;
        if (!string.IsNullOrWhiteSpace(pcbSerial))
            _byPcb[pcbSerial.Trim()] = entry;
    }

    public bool PcbHolds(string? pcbSerial, uint wirePilot)
    {
        if (string.IsNullOrWhiteSpace(pcbSerial) || wirePilot == 0) return false;
        if (!_byPcb.TryGetValue(pcbSerial.Trim(), out var e)) return false;
        if (e.At < DateTime.UtcNow.AddHours(-12)) return false;
        return e.WirePilot == wirePilot || (uint)e.CardId == wirePilot;
    }

    public bool CardHasLiveSession(ServerDbContext db, uint wirePilot)
    {
        var local = PilotId.ToLocalOrUnmatched(wirePilot);
        if (local <= 0) local = (int)wirePilot;
        var card = db.CardProfiles.FirstOrDefault(x => x.Id == local);
        if (card is null || string.IsNullOrEmpty(card.SessionId)) return false;
        if (_byCard.TryGetValue(card.Id, out var e) && e.SessionId == card.SessionId && e.At >= DateTime.UtcNow.AddHours(-12))
            return true;
        return !string.IsNullOrEmpty(card.SessionId);
    }

    public CardProfile? CardForPcb(ServerDbContext db, string? pcbSerial)
    {
        if (string.IsNullOrWhiteSpace(pcbSerial)) return null;
        if (!_byPcb.TryGetValue(pcbSerial.Trim(), out var e)) return null;
        if (e.At < DateTime.UtcNow.AddHours(-12)) return null;
        return db.CardProfiles.FirstOrDefault(x => x.Id == e.CardId && x.SessionId == e.SessionId);
    }
}
