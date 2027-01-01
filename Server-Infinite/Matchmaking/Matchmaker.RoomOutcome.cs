namespace ServerInfinite.Matchmaking;

/// <summary>[2026-12-10 room outcome] Why a room ended, for the Client's room card, and the searching cab's own queue count.
/// Both are additive words / numbers in replies (older Clients ignore them). No ids of other players, no addresses.</summary>
public sealed partial class Matchmaker
{
    /// <summary>roomId -> (end reason, when). "played" (a battle report came in), "noshow" (a seat never showed up), "failed" (the humans
    /// left within RoomFailSeconds of the match). Kept after the room view is gone, so the card can still say why.</summary>
    private readonly Dictionary<uint, (string Reason, double At)> _roomOutcome = new();
    /// <summary>am -> the last room this card was put into (the room view is forgotten as soon as the cab searches again).</summary>
    private readonly Dictionary<uint, uint> _lastRoomByAm = new();
    private const int RoomOutcomeMax = 2048;

    private static int OutcomeRank(string r) => r switch { "played" => 3, "noshow" => 2, "failed" => 1, _ => 0 };

    /// <summary>Call under _gate. A stronger reason wins: a room with a battle report is "played" even if it later looked failed.</summary>
    private void NoteRoomOutcome(uint roomId, string reason, double now)
    {
        if (roomId == 0) return;
        if (reason == "played")
        {
            MixRoomCompleted(roomId, now);
            ObserveMixWinner(roomId, now);
            RetryRoomPlayed(roomId, now);
        }
        PairTransportRevokeRoom(roomId);
        if (_roomOutcome.TryGetValue(roomId, out var had) && OutcomeRank(had.Reason) >= OutcomeRank(reason)) return;
        _roomOutcome[roomId] = (reason, now);
        Relay?.Checkpoint(roomId, reason);
        if (reason != "played") NotePortStatus(roomId, now);   // [2026-12-11 room issues] the cabs' router state, while the room is still tracked
        if (_curRooms.TryGetValue(roomId, out var cr))
            foreach (var s in cr.Seats) if (s.Human && !s.Foreign && s.AmId != 0) _lastRoomByAm[s.AmId] = roomId;
        if (_roomOutcome.Count > RoomOutcomeMax)
            foreach (var k in _roomOutcome.OrderBy(kv => kv.Value.At).Take(_roomOutcome.Count - RoomOutcomeMax).Select(kv => kv.Key).ToList())
            { _roomOutcome.Remove(k); _roomIssues.Remove(k); }   // [2026-12-11 room issues] kept exactly as long as the outcome
        if (_lastRoomByAm.Count > RoomOutcomeMax * 4)
            foreach (var k in _lastRoomByAm.Where(kv => !_roomOutcome.ContainsKey(kv.Value)).Select(kv => kv.Key).ToList())
                _lastRoomByAm.Remove(k);
    }

    /// <summary>Call under _gate: the outcome word for the room view: played / noshow / failed, else "drop" when someone dropped, else null.</summary>
    private string? EndReasonOf(uint roomId, string? ended) =>
        _roomOutcome.TryGetValue(roomId, out var o) ? o.Reason : ended == "drop" ? "drop" : null;

    /// <summary>The last room of this card and why it ended (null = no room known, or no reason yet).</summary>
    public (uint RoomId, string EndReason)? LastRoomOutcome(uint pilotId)
    {
        if (pilotId == 0) return null;
        lock (_gate)
        {
            uint roomId;
            if (_curByAm.TryGetValue(pilotId, out var cur)) roomId = cur;
            else if (!_lastRoomByAm.TryGetValue(pilotId, out roomId)) return null;
            if (_roomOutcome.TryGetValue(roomId, out var o)) return (roomId, o.Reason);
            if (_curRooms.TryGetValue(roomId, out var cr) && cr.EndReason == "drop") return (roomId, "drop");
            return null;
        }
    }

    /// <summary>
    /// The searching card's own queue count, the same number the NOCPU hold line logs as compatible-humans: humans in its unit plus every
    /// waiting unit it could share a room with, out of the humans a room needs (4, or 2 in a 1on1 world). Null when the card is not
    /// waiting in a public queue (in a room, a team-up pair search, a custom room). Counts only; never who.
    /// </summary>
    public (int Humans, int Needed)? QueueCount(uint pilotId, double now)
    {
        if (pilotId == 0) return null;
        lock (_gate)
        {
            var a = _queue.FirstOrDefault(x => x.Room == null && x.Remote == null && x.AmIds.Contains(pilotId));
            if (a == null || a.Pair || a.CustomRoomId > 0) return null;
            var needed = a.OneOnOne ? 2 : 4;
            var humans = a.Humans.Count() + _queue
                .Where(u => !ReferenceEquals(u, a) && u.Room == null && u.World == a.World && Compatible(a, u, now, ignoreSoft: true))
                .Sum(u => u.Humans.Count());
            return (Math.Min(humans, needed), needed);
        }
    }
}
