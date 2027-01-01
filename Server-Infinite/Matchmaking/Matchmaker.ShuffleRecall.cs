using ServerInfinite.RelayFallback;

namespace ServerInfinite.Matchmaking;

public sealed record ShuffleMergeNotice(string Owner, uint RoomId, uint[] Nodes, double Seconds, bool Accepted);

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
    private sealed record ShuffleMerge(uint Room, uint[] Nodes, double Until, string Owner, string[] Homes);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, ShuffleMerge> _shuffleMerges = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(uint Room, string Home), byte> _shuffleMergeAcks = new();

    private ShuffleMerge? ShuffleMergeFor(Unit u, double now) =>
        _shuffleMerges.Values.FirstOrDefault(m => now <= m.Until && u.NodeIds.Overlaps(m.Nodes));

    private bool ShuffleMergeCompatible(Unit a, Unit b, double now)
    {
        var ma = ShuffleMergeFor(a, now);
        var mb = ShuffleMergeFor(b, now);
        return (ma == null || b.NodeIds.All(ma.Nodes.Contains)) &&
               (mb == null || a.NodeIds.All(mb.Nodes.Contains));
    }

    private bool ShuffleMergeHeld(Unit u, double now) => ShuffleMergeFor(u, now) != null;

    public IReadOnlyList<ShuffleMergeNotice> ExportShuffleMerges(double now) =>
        _shuffleMerges.Values.Where(m => m.Until > now).Take(RoomTrackMax)
            .Select(m => new ShuffleMergeNotice(m.Owner, m.Room, m.Nodes, m.Until - now, m.Owner != FedSelfId)).ToArray();

    public void NotePeerShuffleMerges(string home, IReadOnlyList<ShuffleMergeNotice> notices, double now)
    {
        lock (_gate)
        {
            if (!FedEnabled || !ShuffleInSessionRecall || !ShuffleNextSearchMerge) return;
            foreach (var notice in notices.Take(RoomTrackMax))
            {
                if (notice.Nodes.Length != 4 || notice.Nodes.Distinct().Count() != 4 ||
                    !double.IsFinite(notice.Seconds) || notice.Seconds <= 0 || notice.Seconds > 60) continue;
                if (notice.Owner == FedSelfId)
                {
                    if (notice.Accepted && _shuffleMerges.TryGetValue(notice.RoomId, out var own) &&
                        own.Owner == FedSelfId && own.Homes.Contains(home) && own.Nodes.ToHashSet().SetEquals(notice.Nodes))
                        _shuffleMergeAcks.TryAdd((notice.RoomId, home), 0);
                    continue;
                }
                if (notice.Owner != home || notice.Accepted) continue;
                if (_shuffleMerges.TryGetValue(notice.RoomId, out var have))
                {
                    if (have.Owner == home && have.Nodes.ToHashSet().SetEquals(notice.Nodes)) continue;
                    continue;
                }
                var mine = notice.Nodes.Where(_localCabinets.Contains).ToArray();
                var units = _queue.Where(u => u.Remote == null && u.NodeIds.Overlaps(mine)).ToList();
                if (mine.Length == 0 || units.SelectMany(u => u.NodeIds).Count() != mine.Length ||
                    units.Any(u => !ShuffleNextSearch(u) || u.Room != null || u.Reserved != null ||
                        ShuffleMergeHeld(u, now) || !HumanFirstEligible(u, now) || Lagging(u, now))) continue;
                _shuffleMerges[notice.RoomId] = new(notice.RoomId, notice.Nodes, now + notice.Seconds, home, Array.Empty<string>());
            }
        }
    }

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

    /// <summary>Call under _gate from TryMatch. Reserve compatible Mix waiters before recalling a local in-session pair.</summary>
    private void TryIssueShuffleRecall(double now)
    {
        if (!ShuffleInSessionRecall || !ShuffleNextSearchMerge) return;
        PruneShuffleRecalls(now);
        var waiting = _queue.Concat(_remote.Values.Where(u => u.Remote!.ExpiresAt > now))
            .Where(u => u.Room == null && u.Reserved == null && ShuffleNextSearch(u) &&
                !ShuffleMergeHeld(u, now) && HumanFirstEligible(u, now) && !Lagging(u, now) &&
                NetcodeGateOf(u) == NetcodeRefusal.None).OrderBy(QueueSince).ToList();
        foreach (var tr in _rooms.Values.ToList())
        {
            if (tr.Room.World != 23 || tr.Room.Humans != 2) continue;
            if (!_fetchedRooms.Contains(tr.Room.RoomId)) continue;
            if (tr.Ended.Count > 0) continue;
            if (tr.ShuffleRecallIssued) continue;
            if (_shuffleRecalls.ContainsKey(tr.Room.RoomId)) continue;
            // A foreign waiting home must reserve its seat before we interrupt the battle.
            // Original cross-home pairs still use their existing per-home signals.
            if (tr.Humans.Count == 2)
            {
                var originals = tr.Units.Where(u => u.Remote == null).ToList();
                if (originals.Sum(u => u.Humans.Count()) != 2) continue;
                if (!_shuffleMerges.TryGetValue(tr.Room.RoomId, out var merge))
                {
                    var pair = Combinations(waiting, 2).FirstOrDefault(ws =>
                    {
                        var all = originals.Concat(ws).ToList();
                        return all.Sum(u => u.Slots) == 4 &&
                            all.SelectMany((a, i) => all.Skip(i + 1).Select(b => (a, b)))
                                .All(p => Compatible(p.a, p.b, now, ignoreSoft: true)) &&
                            PingHardCapAllows(all, now) && MaxP2pAllows(all, now) && SideSplits(all).Any();
                    });
                    if (pair == null) continue;
                    var members = tr.Humans.Select(c => c.NodeId).Concat(pair.SelectMany(u => u.NodeIds)).ToArray();
                    var homes = pair.Where(u => u.Remote != null).Select(u => u.Remote!.Home).Distinct().ToArray();
                    _shuffleMerges[tr.Room.RoomId] = merge = new(tr.Room.RoomId, members,
                        now + Math.Clamp(ShuffleRecallSeconds, 5, 60), FedSelfId, homes);
                }
                if (merge.Owner != FedSelfId || !merge.Homes.All(h => _shuffleMergeAcks.ContainsKey((merge.Room, h)))) continue;
            }
            else if (waiting.Sum(u => u.Humans.Count()) < 2) continue;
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
            tr.ShuffleRecallIssued = true;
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
        foreach (var room in _shuffleMerges.Where(m => now > m.Value.Until).Select(m => m.Key).ToArray())
            _shuffleMerges.TryRemove(room, out _);
        foreach (var ack in _shuffleMergeAcks.Keys.Where(k => !_shuffleMerges.ContainsKey(k.Room)))
            _shuffleMergeAcks.TryRemove(ack, out _);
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
