using ServerInfinite.RelayFallback;

namespace ServerInfinite.Matchmaking;

public sealed partial class Matchmaker
{
    /// <summary>
    /// Mix Match in-session recall. Off by default. When on together with
    /// <see cref="ShuffleNextSearchMerge"/>, two later Mix solos waiting while a fetched
    /// 2-human Mix room is in session cause the server to ask those two in-session cabinets
    /// to return to matching. The first 1v1 is not delayed. A fetched room is never modified.
    /// The 2v2 forms after those cabinets re-enter matching. Live defaults stay off.
    /// </summary>
    public bool ShuffleInSessionRecall { get; set; } = false;

    /// <summary>Seconds a recall stays visible to the Client and hook after it is issued.</summary>
    public double ShuffleRecallSeconds { get; set; } = 30;

    public const string ShuffleRecallAction = "leave-room-and-search";
    public sealed record ShuffleRecallSignal(uint RoomId, uint World, string Action, string Reason, double Until);

    private sealed class ShuffleRecall
    {
        public required uint RoomId;
        public required uint[] Nodes;
        public required uint[] Pilots;
        public required double Until;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, ShuffleRecall> _shuffleRecalls = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, uint> _shuffleRecallByPilot = new();

    /// <summary>The pending Mix recall for this card, or null. Used by GET /tag/room and POST /tag/presence.</summary>
    public ShuffleRecallSignal? ShuffleRecallFor(uint pilotId, double now)
    {
        if (pilotId == 0) return null;
        PruneShuffleRecalls(now);
        if (!_shuffleRecallByPilot.TryGetValue(pilotId, out var roomId) ||
            !_shuffleRecalls.TryGetValue(roomId, out var rec) || now > rec.Until)
            return null;
        return new ShuffleRecallSignal(rec.RoomId, 23, ShuffleRecallAction, "mix-merge", rec.Until);
    }

    /// <summary>Relay payload for a seat whose room is being recalled, or null.</summary>
    internal byte[]? ShuffleRecallRelayPayload(uint roomId, uint nodeId, double now)
    {
        PruneShuffleRecalls(now);
        if (!_shuffleRecalls.TryGetValue(roomId, out var rec) || now > rec.Until) return null;
        if (!rec.Nodes.Contains(nodeId)) return null;
        return RelayWire.ShuffleRecallPayload(roomId, 23, RelayWire.ShuffleRecallReturnToMatching);
    }

    /// <summary>Call under _gate from TryMatch. Issue a recall when two Mix solos are waiting on an in-session 1v1.</summary>
    private void TryIssueShuffleRecall(double now)
    {
        if (!ShuffleInSessionRecall || !ShuffleNextSearchMerge) return;
        PruneShuffleRecalls(now);
        var waiting = _queue.Where(u => u.Room == null && ShuffleNextSearch(u)).ToList();
        if (waiting.Sum(u => u.Humans.Count()) < 2) return;
        foreach (var tr in _rooms.Values.ToList())
        {
            if (tr.Room.World != 23 || tr.Humans.Count != 2) continue;
            if (!_fetchedRooms.Contains(tr.Room.RoomId)) continue;
            if (tr.Ended.Count >= tr.Humans.Count) continue;
            if (_shuffleRecalls.ContainsKey(tr.Room.RoomId)) continue;
            var pilots = tr.Humans.Select(h => tr.AmByNode.TryGetValue(h.NodeId, out var am) ? am : 0u)
                .Where(am => am != 0).Distinct().ToArray();
            var nodes = tr.Humans.Select(h => h.NodeId).ToArray();
            var rec = new ShuffleRecall
            {
                RoomId = tr.Room.RoomId,
                Nodes = nodes,
                Pilots = pilots,
                Until = now + Math.Max(5, ShuffleRecallSeconds),
            };
            _shuffleRecalls[rec.RoomId] = rec;
            foreach (var p in pilots) _shuffleRecallByPilot[p] = rec.RoomId;
            if (Relay != null) Relay.ShuffleRecallSeat = ShuffleRecallRelayPayload;
            Log?.Invoke($"SHUFFLE recall mix-match room={rec.RoomId} nodes=[{string.Join(",", nodes)}] " +
                        $"pilots=[{string.Join(",", pilots)}]: two more solos are waiting; ask the in-session cabinets to leave the room and search again");
        }
    }

    private void NoteShuffleRecallReentry(Unit t, double now)
    {
        if (_shuffleRecalls.Count == 0) return;
        foreach (var c in t.Humans)
        {
            foreach (var rec in _shuffleRecalls.Values.ToList())
            {
                if (!rec.Nodes.Contains(c.NodeId)) continue;
                Log?.Invoke($"SHUFFLE recall mix-match room={rec.RoomId} node={c.NodeId}: cabinet returned to matching");
            }
        }
        PruneShuffleRecalls(now);
        foreach (var rec in _shuffleRecalls.Values.ToList())
        {
            var back = rec.Nodes.All(n => _queue.Any(u => u.Room == null && u.NodeIds.Contains(n)));
            if (!back) continue;
            ClearShuffleRecall(rec);
            Log?.Invoke($"SHUFFLE recall mix-match room={rec.RoomId}: both in-session cabinets are searching again");
        }
    }

    private void PruneShuffleRecalls(double now)
    {
        foreach (var rec in _shuffleRecalls.Values.Where(r => now > r.Until).ToList())
            ClearShuffleRecall(rec);
    }

    private void ClearShuffleRecall(ShuffleRecall rec)
    {
        _shuffleRecalls.TryRemove(rec.RoomId, out _);
        foreach (var p in rec.Pilots)
            if (_shuffleRecallByPilot.TryGetValue(p, out var room) && room == rec.RoomId)
                _shuffleRecallByPilot.TryRemove(p, out _);
    }
}
