using System.Diagnostics;

namespace ServerInfinite.Matchmaking;

internal sealed record PartnerNetcodeEvidence(NetcodeStatus Status, string? Profile, DllSet Dlls, double Remaining);
internal sealed record PartnerNetcodeQuery(string Home, uint Leader, uint Pilot, long Revision);

public sealed partial class Matchmaker
{
    internal Func<uint, PartnerNetcodeEvidence?>? OwnPartnerNetcodeOf { get; set; }
    internal Func<double> PartnerNetcodeClock { get; set; } =
        () => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    private sealed record PartnerNetcodeLookup(string Home, uint Leader, uint Partner,
        uint LeaderNode, uint PartnerNode, string LeaderSerial, string PartnerSerial)
    {
        public double Until, QueryUntil, Asked = double.NegativeInfinity;
        public long Revision;
        public PartnerNetcodeEvidence? Evidence;
        public double EvidenceUntil;

        public bool Matches(Unit u) => u.Remote == null && u.Humans.Count() == 2 &&
            u.LeaderNode == LeaderNode && u.Clients.Zip(u.Players).Count(x =>
                (x.Second.BanapassportAmId == Leader && x.First.NodeId == LeaderNode && x.First.PcbSerial == LeaderSerial) ||
                (x.Second.BanapassportAmId == Partner && x.First.NodeId == PartnerNode && x.First.PcbSerial == PartnerSerial)) == 2;
    }

    private readonly Dictionary<(uint Leader, uint Partner), PartnerNetcodeLookup> _partnerNetcode = new();
    private long _partnerNetcodeRevision;
    private sealed record PartnerHome(uint Room, uint Leader, string PilotKey, string LeaderSerial,
        string PartnerSerial, string Home, double At);
    private readonly Dictionary<(uint Room, uint Leader, string PilotKey), PartnerHome> _partnerHomes = new();

    private void RememberPartnerHomes(CurRoom room)
    {
        foreach (var leader in room.Seats.Where(s => s.Human && !s.Foreign && s.AmId != 0))
        foreach (var partner in room.Seats.Where(s => s.Human && s.Foreign && s.PilotKey is { Length: 16 } &&
            s.Home is { Length: > 0 } && s.Home != SelfHome))
        {
            var key = (room.RoomId, leader.AmId, partner.PilotKey!);
            _partnerHomes[key] = new PartnerHome(room.RoomId, leader.AmId, partner.PilotKey!,
                leader.Serial, partner.Serial, partner.Home!, room.At);
        }
        foreach (var key in _partnerHomes.OrderBy(x => x.Value.At).Take(Math.Max(0, _partnerHomes.Count - 4096))
            .Select(x => x.Key).ToArray()) _partnerHomes.Remove(key);
    }

    private void PreparePartnerNetcode(Unit u, double now)
    {
        if (!FedEnabled || u.Remote != null || u.Humans.Count() != 2 || NetcodeStatusOf == null) return;
        var members = u.Clients.Zip(u.Players).Where(x => Unit.IsHuman(x.First)).ToArray();
        if (members.Length != 2 || members.Any(x => x.First.NodeId == 0) ||
            members.Select(x => x.First.NodeId).Distinct().Count() != 2) return;
        var leader = members.SingleOrDefault(x => x.First.NodeId == u.LeaderNode);
        if (leader.First == null || leader.Second.BanapassportAmId == 0 ||
            NetcodeGate.Verdict(NetcodeStatusOf(leader.Second.BanapassportAmId),
                RequireNetcodeActive, RequireFileChecks, MinClientVersion) != NetcodeRefusal.None) return;
        var partner = members.Single(x => x.First.NodeId != u.LeaderNode);
        var am = partner.Second.BanapassportAmId;
        if (am == 0 || am == leader.Second.BanapassportAmId || NetcodeStatusOf(am) != null) return;
        // Shuffled teammates can come from the other original side. Card blocks are not cabinet homes.
        var seat = _partnerHomes.Values.Where(s => s.Leader == leader.Second.BanapassportAmId &&
            now - s.At <= CurrentRoomMaxAge && s.PilotKey == SeatPilotKey(s.Room, am) &&
            s.LeaderSerial == leader.First.PcbSerial && s.PartnerSerial == partner.First.PcbSerial)
            .OrderByDescending(s => s.At).FirstOrDefault();
        var key = (leader.Second.BanapassportAmId, am);
        if (_partnerNetcode.TryGetValue(key, out var prior) && prior.Matches(u) &&
            (seat == null || seat.Home == prior.Home || prior.EvidenceUntil > now))
        {
            prior.Until = now + 1200;
            prior.QueryUntil = now + 30;
            return;
        }
        if (seat == null) return;
        foreach (var k in _partnerNetcode.Where(x => x.Value.Until < now).Select(x => x.Key).ToArray())
            _partnerNetcode.Remove(k);
        if (_partnerNetcode.Count >= 256 && !_partnerNetcode.ContainsKey(key)) return;
        _partnerNetcode[key] = new PartnerNetcodeLookup(seat.Home, leader.Second.BanapassportAmId, am,
            leader.First.NodeId, partner.First.NodeId, leader.First.PcbSerial, partner.First.PcbSerial)
            { Until = now + 1200, QueryUntil = now + 30, Revision = ++_partnerNetcodeRevision };
    }

    internal List<PartnerNetcodeQuery> PartnerNetcodeQueries(double now)
    {
        var queries = new List<PartnerNetcodeQuery>();
        var counts = new Dictionary<string, int>();
        lock (_gate)
        {
            foreach (var key in _partnerHomes.Where(x => now - x.Value.At > CurrentRoomMaxAge).Select(x => x.Key).ToArray())
                _partnerHomes.Remove(key);
            foreach (var (key, lookup) in _partnerNetcode.OrderBy(x => x.Value.Asked).ToArray())
            {
                if (_byNode.TryGetValue(lookup.LeaderNode, out var active) && lookup.Matches(active))
                {
                    lookup.Until = now + 1200;
                    lookup.QueryUntil = now + 30;
                }
                if (lookup.Until < now) { _partnerNetcode.Remove(key); continue; }
                if (lookup.QueryUntil < now || now - lookup.Asked < Math.Max(4, PartnerAskEvery) ||
                    counts.GetValueOrDefault(lookup.Home) >= 16) continue;
                lookup.Asked = now;
                counts[lookup.Home] = counts.GetValueOrDefault(lookup.Home) + 1;
                queries.Add(new PartnerNetcodeQuery(lookup.Home, lookup.Leader, lookup.Partner, lookup.Revision));
            }
        }
        return queries;
    }

    internal PartnerNetcodeEvidence? OwnPartnerNetcode(uint am) => OwnPartnerNetcodeOf?.Invoke(am);

    internal void NotePartnerNetcode(string home, uint leader, uint am, long revision, PartnerNetcodeEvidence? evidence, double sent, double now)
    {
        lock (_gate)
        {
            if (!_partnerNetcode.TryGetValue((leader, am), out var lookup) || lookup.Home != home ||
                lookup.Revision != revision || lookup.Until < now) return;
            lookup.Evidence = evidence;
            lookup.EvidenceUntil = evidence == null ? now : sent + Math.Min(30, Math.Max(0, evidence.Remaining));
        }
    }

    private PartnerNetcodeEvidence? PartnerEvidence(Unit u, uint am)
    {
        var now = PartnerNetcodeClock();
        return u.Players.Count > 0 && _partnerNetcode.TryGetValue((u.Players[0].BanapassportAmId, am), out var lookup) && lookup.Matches(u) &&
            lookup.Until >= now && lookup.EvidenceUntil > now ? lookup.Evidence : null;
    }

    private NetcodeStatus? ResolvedNetcodeStatus(Unit u, uint am) =>
        NetcodeStatusOf?.Invoke(am) ?? PartnerEvidence(u, am)?.Status;

    private string? ResolvedNetcodeProfile(Unit u, uint am) =>
        NetcodeStatusOf?.Invoke(am) != null ? NetcodeProfileOf?.Invoke(am) :
            PartnerEvidence(u, am)?.Profile ?? NetcodeProfileOf?.Invoke(am);

    private DllSet ResolvedDlls(Unit u, uint am) =>
        NetcodeStatusOf?.Invoke(am) != null ? LookupLocal(am) :
            PartnerEvidence(u, am)?.Dlls ?? LookupLocal(am);
}
