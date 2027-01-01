namespace ServerInfinite.Matchmaking;

public sealed record MixRoomEnds(uint RoomId, uint[] Nodes);

public sealed partial class Matchmaker
{
    private readonly Dictionary<uint, (HashSet<uint> Nodes, double At)> _mixRoomEnds = new();
    private readonly Dictionary<uint, double> _mixPeerEndAt = new();

    private void RememberMixRoomEnd(RoomTrack room, uint node, double now)
    {
        if (!ShuffleNextSearchMerge || room.Room.World != 23 || room.Room.Humans != 2) return;
        if (!_mixRoomEnds.TryGetValue(room.Room.RoomId, out var ended))
            ended = (new HashSet<uint>(), now);
        ended.Nodes.Add(node);
        _mixRoomEnds[room.Room.RoomId] = (ended.Nodes, now);
        if (_mixRoomEnds.Count > RoomTrackMax)
            _mixRoomEnds.Remove(_mixRoomEnds.MinBy(x => x.Value.At).Key);
    }

    public IReadOnlyList<MixRoomEnds> ExportMixRoomEnds(double now)
    {
        lock (_gate)
        {
            foreach (var room in _mixRoomEnds.Where(x => now - x.Value.At > 900).Select(x => x.Key).ToArray())
                _mixRoomEnds.Remove(room);
            return _mixRoomEnds.Select(x => new MixRoomEnds(x.Key, x.Value.Nodes.ToArray())).ToArray();
        }
    }

    public void NotePeerMixRoomEnds(string home, IReadOnlyList<MixRoomEnds> ends, double now)
    {
        lock (_gate)
        {
            if (!FedEnabled || !ShuffleNextSearchMerge || home == FedSelfId) return;
            foreach (var ended in ends.Take(RoomTrackMax))
            {
                if (!_rooms.TryGetValue(ended.RoomId, out var room) ||
                    room.Room.World != 23 || room.Room.Humans != 2) continue;
                var own = room.Room.Clients.Where(c => room.Room.ForeignHome?.GetValueOrDefault(c.Client) == home)
                    .Select(c => c.Client.NodeId).ToHashSet();
                if (ended.Nodes.Take(2).Any(own.Contains))
                    _mixPeerEndAt.TryAdd(ended.RoomId, now);
            }
            SweepMixRoomEnds(now);
        }
    }

    private void SweepMixRoomEnds(double now)
    {
        foreach (var room in _mixPeerEndAt.Keys.Where(r => !_rooms.ContainsKey(r)).ToArray())
            _mixPeerEndAt.Remove(room);
        foreach (var room in _rooms.Values.Where(r => ShuffleNextSearchMerge &&
                     r.Room.World == 23 && r.Room.Humans == 2).ToArray())
        {
            var since = room.Ended.Values.Select(x => x.At)
                .Append(_mixPeerEndAt.GetValueOrDefault(room.Room.RoomId, double.PositiveInfinity)).Min();
            if (now - since < 30) continue;
            var remaining = room.Humans.Where(c => !room.Ended.ContainsKey(c.NodeId)).ToArray();
            foreach (var seat in remaining)
            {
                RoomEnd(room.Room.RoomId, seat.NodeId, now, "mix-peer-left timeout after 30s");
                _ended[seat.NodeId] = now;
            }
            foreach (var unit in room.Units.Where(u => u.Remote == null && remaining.Any(c => u.NodeIds.Contains(c.NodeId))))
            {
                unit.Room = null;
                Drop(unit);
                StatusSearchEnded(unit);
            }
            CurForget(room.Room.RoomId);
        }
    }
}
