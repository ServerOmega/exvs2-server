namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-12 pair re-entry hold] After a match a human team (two cabs on one side) normally re-enters as one search with both nodes.
/// When the team breaks up instead, each cab searches alone with the game's CPU partner ("N"), usually a few seconds apart. The first cab
/// to arrive used to be placed at once (PlaceCpuPartnerTeams: a full room against two humans) with that CPU partner, although its real
/// teammate was about to enter: arcade teams never get CPU fill.
///
/// A queued search that is a single human plus a CPU partner, whose human entered its last room together with a human teammate (one team
/// search of two humans, within <see cref="ContinuePairWindow"/>; two solos the matchmaker put on one side do not count), and whose teammate
/// has not entered a new search yet, is held out of matching for at most
/// <see cref="PairReentryHoldSeconds"/> seconds counted from its own entry. The hold ends when the teammate's search arrives or when the
/// time is up, whichever is first. It never cancels or drops the search (the cab keeps polling and waits in practice as usual) and is not
/// offered to other servers while it lasts. Nothing else changes: all-human searches, teams that entered together and searches whose
/// last room had no human teammate are never held.
/// </summary>
public sealed partial class Matchmaker
{
    /// <summary>Longest hold for the first cab of a broken team, in seconds (0 = off). Off here (tests); config default 6.</summary>
    public double PairReentryHoldSeconds { get; set; }

    /// <summary>Node -> (its teammate's node, the room, when the room was made) for every human that entered a room as one half of a team search.</summary>
    private readonly Dictionary<uint, (uint Mate, uint Room, double At)> _pairMateByNode = new();

    /// <summary>Under _gate, when a room is made: remember the two humans of a team search as each other's teammate.</summary>
    private void NotePairMates(Unit u, Room room)
    {
        if (PairReentryHoldSeconds <= 0 || u.Remote != null || u.Pair || u.OneOnOne || u.Slots != TeamSlots || !u.Clients.All(Unit.IsHuman)) return;
        var a = u.Clients[0].NodeId; var b = u.Clients[1].NodeId;
        if (a == 0 || b == 0 || a == b) return;
        _pairMateByNode[a] = (b, room.RoomId, room.At);
        _pairMateByNode[b] = (a, room.RoomId, room.At);
        if (_pairMateByNode.Count > LastRoomMax)
            foreach (var k in _pairMateByNode.OrderBy(kv => kv.Value.At).Take(_pairMateByNode.Count - LastRoomMax).Select(kv => kv.Key).ToList())
                _pairMateByNode.Remove(k);
    }

    /// <summary>Holds started since start (diagnostics / tests).</summary>
    public int PairReentryHoldCount { get; private set; }

    /// <summary>Holds that ended because the time was up (diagnostics / tests).</summary>
    public int PairReentryHoldExpiredCount { get; private set; }

    /// <summary>Under _gate. True while this queued search waits for its teammate (see the class comment). Logs each start and end once.</summary>
    private bool HeldForTeammate(Unit t, double now)
    {
        var regroupHold = FixedRegroupHeld(t, now, out var recognized);
        if (recognized) return regroupHold;
        if (PairReentryHoldSeconds <= 0 || t.ReentryHold == 2) return false;
        if (t.Room != null || t.Remote != null || t.Pair || t.OneOnOne || t.Slots != TeamSlots || !t.HasCpuPartner) return false;
        var humans = t.Humans.ToList();
        if (humans.Count != 1) return false;
        var me = humans[0].NodeId;
        if (!_pairMateByNode.TryGetValue(me, out var pm) || now < pm.At || now - pm.At > ContinuePairWindow) return false;   // it did not come from a team
        var entered = TeammateEntered(pm.Mate, pm.Room);
        var missingNode = pm.Mate;
        var last = (Room: pm.Room, At: pm.At);
        var waited = now - t.Created;
        if (!entered && waited < PairReentryHoldSeconds)
        {
            if (t.ReentryHold == 0)
            {
                t.ReentryHold = 1;
                PairReentryHoldCount++;
                Log?.Invoke($"PAIR-HOLD node={me} apply={t.ApplyId} room={last.Room}: searching alone with a CPU partner right after a team room, " +
                            $"teammate node={missingNode} has not entered yet; not placed for up to {PairReentryHoldSeconds:0.#}s (still searching, nothing cancelled)");
            }
            return true;
        }
        if (t.ReentryHold == 1)
        {
            t.ReentryHold = 2;
            _pairMateByNode.Remove(me);   // the hold is used up: a later search of this cab is not held for the same room
            if (entered)
                Log?.Invoke($"PAIR-HOLD-END node={me} apply={t.ApplyId} room={last.Room} after {waited:0.#}s: teammate entered; matching as usual");
            else
            {
                PairReentryHoldExpiredCount++;
                Log?.Invoke($"PAIR-HOLD-END node={me} apply={t.ApplyId} room={last.Room} after {waited:0.#}s: no teammate within " +
                            $"{PairReentryHoldSeconds:0.#}s; matching as usual");
            }
        }
        return false;
    }

    /// <summary>Under _gate: the teammate's node has searched again since the room it shared with this cab.</summary>
    private bool TeammateEntered(uint node, uint room) =>
        (_reentryByNode.TryGetValue(node, out var re) && re.Room == room) ||
        _queue.Any(u => u.Room == null && u.NodeIds.Contains(node));
}
