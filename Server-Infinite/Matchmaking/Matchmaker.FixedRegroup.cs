using System.Net;
using nue.protocol.mms;

namespace ServerInfinite.Matchmaking;

public sealed partial class Matchmaker
{
    /// <summary>Experimental roster reconstruction; cabinet acceptance still requires gameplay validation.</summary>
    public bool RegroupFixedPartners { get; set; } = true;   // on by default since 2026-12-17 (config OnlineMatching.RegroupFixedPartners=false turns it off)
    public double FixedRegroupWindowSeconds { get; set; } = 20;
    public double FixedRegroupHoldSeconds { get; set; } = 6;

    private sealed record FixedSeat(uint Node, uint Pilot, string Serial, string Global, string? Source);
    private sealed class FixedPair
    {
        public required FixedSeat A, B;
        public required string Key;
        public uint Room;
        public double At;
        public double? First;
        public bool Used;
        public FixedSeat? Seat(uint node) => A.Node == node ? A : B.Node == node ? B : null;
        public uint Mate(uint node) => A.Node == node ? B.Node : A.Node;
    }

    private readonly Dictionary<uint, FixedPair> _fixedPairs = new();
    private readonly HashSet<uint> _regroupedRooms = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Unit, Dictionary<uint, uint>> _fixedPollApplies = new();
    private double RegroupWindow => double.IsFinite(FixedRegroupWindowSeconds) ? Math.Clamp(FixedRegroupWindowSeconds, 0, 60) : 0;
    private double RegroupHold => double.IsFinite(FixedRegroupHoldSeconds) ? Math.Clamp(FixedRegroupHoldSeconds, 0, Math.Min(10, RegroupWindow)) : 0;

    private void RememberFixedPair(Unit u, Room room)
    {
        if (!RegroupFixedPartners || u.Remote != null || u.Pair || u.OneOnOne ||
            u.Clients.Count != 2 || u.Players.Count != 2 || !u.Clients.All(Unit.IsHuman)) return;
        if (u.NodeIds.Any(n => _lastSideByNode.TryGetValue(n, out var previous) && _regroupedRooms.Contains(previous.Room) &&
            (!_roomOutcome.TryGetValue(previous.Room, out var outcome) || outcome.Reason != "played") &&
            room.At - previous.At <= RoomFailSeconds)) return;
        foreach (var n in u.NodeIds) InvalidateFixedPair(n);
        // A regrouped room that immediately fails cannot create a fresh regroup loop.
        if (_fixedPollApplies.TryGetValue(u, out _))
        {
            if (_regroupedRooms.Count >= LastRoomMax) _regroupedRooms.Clear();
            _regroupedRooms.Add(room.RoomId);
            return;
        }
        var sides = room.Clients.Where(rc => u.NodeIds.Contains(rc.Client.NodeId)).ToArray();
        if (sides.Length != 2 || sides[0].GroupId != sides[1].GroupId) return;
        FixedSeat Snapshot(int i) => new(u.Clients[i].NodeId, u.Players[i].BanapassportAmId,
            u.Clients[i].PcbSerial ?? "", NetDiag.Norm(u.Clients[i].GlobalIpaddress), u.SourceByNode.GetValueOrDefault(u.Clients[i].NodeId));
        var a = Snapshot(0); var b = Snapshot(1);
        if (a.Node == 0 || b.Node == 0 || a.Node == b.Node || a.Pilot == 0 || b.Pilot == 0 || a.Pilot == b.Pilot ||
            a.Serial.Length == 0 || b.Serial.Length == 0 || !FixedAddress(a.Global) || !FixedAddress(b.Global) ||
            NetDiag.SameCabinet(u.Clients[0], u.Clients[1])) return;
        var pair = new FixedPair { A = a, B = b, Key = u.Key, Room = room.RoomId, At = room.At };
        _fixedPairs[a.Node] = _fixedPairs[b.Node] = pair;
        if (_fixedPairs.Count > LastRoomMax)
            foreach (var n in _fixedPairs.OrderBy(x => x.Value.At).Take(_fixedPairs.Count - LastRoomMax).Select(x => x.Key).ToArray())
            { _fixedPairs[n].Used = true; _fixedPairs.Remove(n); }
    }

    private void InvalidateFixedPair(uint node)
    {
        if (_fixedPairs.TryGetValue(node, out var pair)) pair.Used = true;
    }

    private void FixedRegroupRegistration(IReadOnlyList<uint> ids, string? source)
    {
        if (!RegroupFixedPartners) return;
        foreach (var pair in _fixedPairs.Values.Distinct())
            // Registration has no cabinet identity: a shared public IP is not enough to revoke another cab's chance.
            // A later accepted entry with the same cabinet and a new node is checked by ObserveFixedEntry.
            if (ids.Contains(pair.A.Node) || ids.Contains(pair.B.Node)) pair.Used = true;
    }

    private bool IsFixedSplitRequest(Unit u, double now) =>
        RegroupFixedPartners && RegroupWindow > 0 && SplitFixedEntry(u) && _fixedPairs.TryGetValue(u.LeaderNode, out var pair) &&
        !pair.Used && pair.Key == u.Key && pair.Seat(u.LeaderNode) is { } seat && FixedSeatMatches(u, seat) &&
        _byNode.TryGetValue(u.LeaderNode, out var current) && current.Room?.RoomId == pair.Room &&
        (pair.First is not double first || now >= first && now - first <= RegroupWindow) &&
        now >= pair.At && now - pair.At <= ContinuePairWindow;

    private static bool SplitFixedEntry(Unit u) =>
        !u.Pair && !u.OneOnOne && u.Entry != null && u.Clients.Count <= 2 && u.Humans.Count() == 1;

    private static bool FixedSeatMatches(Unit u, FixedSeat seat)
    {
        var i = u.Clients.FindIndex(c => c.NodeId == seat.Node && Unit.IsHuman(c));
        return i >= 0 && i < u.Players.Count && u.Players[i].BanapassportAmId == seat.Pilot &&
            u.Clients[i].PcbSerial == seat.Serial && NetDiag.Norm(u.Clients[i].GlobalIpaddress) == seat.Global &&
            (seat.Source == null || u.SourceByNode.GetValueOrDefault(seat.Node) == seat.Source);
    }

    private bool FixedEntryEligible(Unit u, FixedPair pair, double now)
    {
        if (!SplitFixedEntry(u) || u.Remote != null || u.Room != null || u.Reserved != null || !_queue.Contains(u) ||
            pair.Used || pair.First is not double first || now < first || now - first > RegroupWindow ||
            now < u.Created || now - u.Created >= u.Timeout || now - u.LastSeen > StaleAfter ||
            u.SeenByNode.Values.Any(seen => now - seen > StaleAfter) || Lagging(u, now) || IsQuarantinedUnit(u, now) ||
            NetcodeGateOf(u) != NetcodeRefusal.None || pair.Key != u.Key ||
            pair.Seat(u.LeaderNode) is not { } seat || !FixedSeatMatches(u, seat)) return false;
        if (CardIn == null) return true;
        try { return CardIn(seat.Pilot, now) != false; }
        catch (Exception ex) { Warn?.Invoke($"fixed-regroup: presence lookup failed: {ex.GetType().Name}"); return false; }
    }

    // Called after the accepted entry is installed in _queue/_byNode, never on a refused impersonation.
    private void ObserveFixedEntry(Unit u, double now)
    {
        if (!RegroupFixedPartners) return;
        foreach (var c in u.Humans)
        {
            foreach (var prior in _fixedPairs.Values.Distinct())
                if (prior.Seat(c.NodeId) == null && (prior.A.Serial == c.PcbSerial && prior.A.Global == NetDiag.Norm(c.GlobalIpaddress) ||
                    prior.B.Serial == c.PcbSerial && prior.B.Global == NetDiag.Norm(c.GlobalIpaddress))) prior.Used = true;
            if (!_fixedPairs.TryGetValue(c.NodeId, out var pair) || pair.Used) continue;
            if (!SplitFixedEntry(u) || pair.Key != u.Key || !FixedSeatMatches(u, pair.Seat(c.NodeId)!) ||
                now < pair.At || now - pair.At > ContinuePairWindow)
            {
                pair.Used = true; // Explicit human partner or changed scope/mode is intent, not a reconstruction opportunity.
                continue;
            }
            pair.First ??= now;
        }
    }

    private static bool FixedAddress(string address) => IPAddress.TryParse(address, out var ip) &&
        !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any);

    private bool FixedRegroupHeld(Unit u, double now, out bool recognized)
    {
        recognized = RegroupFixedPartners && RegroupWindow > 0 && _fixedPairs.TryGetValue(u.LeaderNode, out var candidate) &&
            FixedEntryEligible(u, candidate, now);
        if (!recognized || !_fixedPairs.TryGetValue(u.LeaderNode, out var pair)) return false;
        var held = now - pair.First!.Value < RegroupHold;
        if (held && u.ReentryHold == 0)
        {
            u.ReentryHold = 1;
            Log?.Invoke($"fixed-regroup: holding prior room={pair.Room} for at most {RegroupHold:0.#}s");
        }
        return held;
    }

    private void TryFixedRegroup(double now)
    {
        if (!RegroupFixedPartners || RegroupWindow <= 0 || _humanFirstPass || _qualityFallbackPass || _failedPairFallbackPass) return;
        foreach (var pair in _fixedPairs.Values.Distinct().ToArray())
        {
            if (pair.Used || pair.First is not double first) continue;
            if (now - first > RegroupWindow) { pair.Used = true; continue; }
            if (!_byNode.TryGetValue(pair.A.Node, out var a) || !_byNode.TryGetValue(pair.B.Node, out var b) ||
                ReferenceEquals(a, b) || !FixedEntryEligible(a, pair, now) || !FixedEntryEligible(b, pair, now)) continue;
            var ca = Unit.From(SingleEntry(a), a.Created); var cb = Unit.From(SingleEntry(b), b.Created);
            ca.Realms.UnionWith(a.Realms); cb.Realms.UnionWith(b.Realms);
            ca.Key = a.Key; cb.Key = b.Key;
            if (!Compatible(ca, cb, now, ignoreSoft: true) || !PingHardCapAllows(new[] { ca, cb }, now) || !MaxP2pAllows(new[] { ca, cb }, now))
            { pair.Used = true; continue; }
            var entry = SingleEntry(a);
            entry.Groups.Add(new Request.EntryMatching.Group
            {
                Client = ProtoBuf.Serializer.DeepClone(b.Clients[0]),
                Player = ProtoBuf.Serializer.DeepClone(b.Players[0]),
            });
            entry.BlBanapassportAmIds = a.BlAm.Union(b.BlAm).ToArray();
            entry.BlLocIds.Clear(); entry.BlLocIds.AddRange(a.BlLoc.Union(b.BlLoc));
            var team = Unit.From(entry, Math.Min(a.Created, b.Created));
            team.Key = a.Key; team.MergeKey = a.MergeKey; team.ShopTag = a.ShopTag;
            team.RoomGone = a.RoomGone || b.RoomGone;
            team.LastSeen = Math.Min(a.LastSeen, b.LastSeen);
            team.Timeout = Math.Min(a.Created + a.Timeout, b.Created + b.Timeout) - team.Created;
            team.PracticeFrom = Math.Max(a.PracticeFrom, b.PracticeFrom);
            team.RecentTeammates = team.ContinuePair = true;
            team.Realms.UnionWith(a.Realms); team.Realms.UnionWith(b.Realms);
            foreach (var u in new[] { a, b })
            {
                team.SeenByNode[u.LeaderNode] = u.SeenByNode.GetValueOrDefault(u.LeaderNode, u.LastSeen);
                foreach (var kv in u.SourceByNode) team.SourceByNode[kv.Key] = kv.Value;
            }
            var index = Math.Min(_queue.IndexOf(a), _queue.IndexOf(b));
            RemoveRegroupWait(a); RemoveRegroupWait(b);
            _queue.Insert(Math.Min(Math.Max(0, index), _queue.Count), team);
            foreach (var n in team.NodeIds) _byNode[n] = team;
            _fixedPollApplies.Add(team, new() { [a.LeaderNode] = a.ApplyId, [b.LeaderNode] = b.ApplyId });
            pair.Used = true;
            Log?.Invoke($"fixed-regroup: reunited exact previous team room={pair.Room}; humans=2 (cabinet acceptance unverified)");
        }
    }

    private static Request.EntryMatching SingleEntry(Unit u)
    {
        var e = ProtoBuf.Serializer.DeepClone(u.Entry!);
        e.Groups.Clear(); return e;
    }

    private void RemoveRegroupWait(Unit u)
    {
        _queue.Remove(u);
        foreach (var n in u.NodeIds) if (_byNode.GetValueOrDefault(n) == u) _byNode.Remove(n);
        foreach (var k in _exported.Where(x => ReferenceEquals(x.Value, u)).Select(x => x.Key).ToArray()) _exported.Remove(k);
    }

    private uint FixedApplyFor(Unit u, uint node) =>
        _fixedPollApplies.TryGetValue(u, out var applies) ? applies.GetValueOrDefault(node, u.ApplyId) : u.ApplyId;

    private bool ResumeFixedRegroup(Unit incoming, double now)
    {
        if (!RegroupFixedPartners || !_byNode.TryGetValue(incoming.LeaderNode, out var old) ||
            !_fixedPollApplies.TryGetValue(old, out _) || incoming.ApplyId != FixedApplyFor(old, incoming.LeaderNode) ||
            !SplitFixedEntry(incoming) || incoming.Key != old.Key ||
            old.Room is { } room && RoomIsTornDown(room)) return false;
        var i = old.Clients.FindIndex(c => c.NodeId == incoming.LeaderNode);
        if (i < 0 || !FixedSeatMatches(incoming, new FixedSeat(old.Clients[i].NodeId, old.Players[i].BanapassportAmId,
                old.Clients[i].PcbSerial, NetDiag.Norm(old.Clients[i].GlobalIpaddress), old.SourceByNode.GetValueOrDefault(incoming.LeaderNode))))
            return false;
        old.LastSeen = now; old.SeenByNode[incoming.LeaderNode] = now;
        return true;
    }

}
