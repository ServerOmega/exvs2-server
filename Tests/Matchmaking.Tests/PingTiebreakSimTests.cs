using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;
using Xunit.Abstractions;

namespace Matchmaking.Tests;

// [exvs2-lobbies 2026-11-23] Local simulation of the ping tiebreak: same arrivals (seeded), tiebreak on vs off.
// Cabinets poll every second; rooms form as soon as the matchmaker allows, so the tiebreak only engages when several
// valid rooms exist at once (ranked bands widening, connection filters releasing searches together).
// Prints a table (dotnet test --filter PingTiebreakSimTests --logger "console;verbosity=detailed").
public class PingTiebreakSimTests(ITestOutputHelper output)
{
    private sealed record SimResult(int Rooms, double MeanWait, double P95Wait, double MaxWait, double MeanWorst, double P95Worst,
        double ShareUnder100, int Picks, int Unmatched);

    private static readonly double[] Rtts = { 12, 18, 25, 35, 50, 70, 95, 130, 170 };

    private static SimResult Run(string scenario, bool ping, int seed, double hours = 2)
    {
        var rng = new Random(seed);
        var conns = new Dictionary<uint, PlayerConn>();
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: seed)
        {
            StaleAfter = 1e6, ConnFilterEnabled = scenario == "filtered", ConnFilterWidenSteps = new double[] { 60, 120 },
            ConnectionOf = am => conns.TryGetValue(am, out var c) ? c : PlayerConn.Default,
            PingTiebreak = ping,
        };
        var waiting = new Dictionary<uint, (double At, double Rtt)>();
        var waits = new List<double>();
        var worst = new List<double>();
        uint node = 10_000, am = 0;
        var end = hours * 3600;
        var meanGap = scenario == "ranked" ? 5.0 : 6.0;
        var next = 0.0;
        for (var t = 0.0; t < end; t += 1)
        {
            while (next <= t)
            {
                var rtt = Rtts[rng.Next(Rtts.Length)];
                var id = ++am;
                var link = scenario == "filtered" && rng.NextDouble() < 0.3 ? LinkKind.Wifi : LinkKind.Wired;
                var pref = scenario == "filtered" && link == LinkKind.Wired && rng.NextDouble() < 0.35 ? ConnPref.WiredOnly : ConnPref.Anyone;
                conns[id] = new PlayerConn(link, pref) { Bars = 4, RttMs = rng.NextDouble() < 0.1 ? null : rtt };
                var e = new Request.EntryMatching
                {
                    ApplyId = 1, MatchingTimeout = 600, Myplayer = new Player { BanapassportAmId = id },
                    Myclient = new Client
                    {
                        NodeId = ++node, PcbSerial = $"P{node}", LocId = $"L{node}", PrefCode = 13,
                        NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
                    },
                    World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = scenario == "ranked" ? 13u : 23u }
                };
                e.Myclient.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
                e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
                e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = scenario == "ranked" ? 2 : 0 });
                e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = scenario == "ranked" ? rng.Next(1, 7) : 0 });
                mm.Entry(e, t);
                waiting[node] = (t, conns[id].RttMs ?? -1);
                next += -Math.Log(1 - rng.NextDouble()) * meanGap;
            }
            foreach (var n in waiting.Keys.ToList())
            {
                if (!waiting.ContainsKey(n)) continue;
                var room = mm.Check(n, t).Room;
                if (room == null) continue;
                var members = room.Clients.Select(c => c.Client.NodeId).Where(waiting.ContainsKey).ToList();
                var r = members.Select(m => waiting[m].Rtt).Where(x => x >= 0).ToList();
                double w = 0;
                for (var i = 0; i < r.Count; i++) for (var j = i + 1; j < r.Count; j++) w = Math.Max(w, r[i] + r[j]);
                worst.Add(w);
                foreach (var m in members) { waits.Add(t - waiting[m].At); waiting.Remove(m); }
            }
        }
        double P(List<double> xs, double q) => xs.Count == 0 ? 0 : xs.OrderBy(x => x).ElementAt((int)Math.Min(xs.Count - 1, Math.Floor(q * xs.Count)));
        return new SimResult(worst.Count, waits.Average(), P(waits, 0.95), waits.Max(), worst.Average(), P(worst, 0.95),
            worst.Count(x => x <= 100) / (double)worst.Count, mm.PingTiebreakPicks, waiting.Count);
    }

    private static Request.EntryMatching SimEntry(uint node, uint am, uint world)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, MatchingTimeout = 600, Myplayer = new Player { BanapassportAmId = am },
            Myclient = new Client
            {
                NodeId = node, PcbSerial = $"P{node}", LocId = $"L{node}", PrefCode = 13,
                NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
            },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myclient.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        return e;
    }

    /// <summary>Cross-server fill: this host ("la") plus a near peer ("near", 10 ms hop) and a far peer ("far", 140 ms
    /// hop) whose quiet queues export their searches after 10 s. The host fills its rooms from both peers' tickets.</summary>
    private static SimResult RunCross(bool ping, int seed, double hours = 2)
    {
        var rng = new Random(seed);
        var conns = new Dictionary<uint, PlayerConn>();
        var hops = new Dictionary<string, double> { ["near"] = 10, ["far"] = 140 };
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: seed)
        {
            StaleAfter = 1e6, ConnectionOf = am => conns.TryGetValue(am, out var c) ? c : PlayerConn.Default,
            PingTiebreak = ping, FedEnabled = true, FedSelfId = "la", CrossAfterSeconds = 10,
            FedHopRttMs = h => hops.TryGetValue(h, out var x) ? x : null,
        };
        var local = new Dictionary<uint, (double At, double Rtt)>();
        var remote = new Dictionary<string, List<(string Id, uint Node, uint Am, double At, double Rtt)>> { ["near"] = new(), ["far"] = new() };
        var homeOf = new Dictionary<uint, (string Home, double Rtt)>();
        var waits = new List<double>(); var worst = new List<double>();
        uint node = 10_000, am = 0, rnode = 500_000;
        var next = new Dictionary<string, double> { ["la"] = 0, ["near"] = 0, ["far"] = 0 };
        var gap = new Dictionary<string, double> { ["la"] = 12, ["near"] = 20, ["far"] = 20 };
        var unmatched = 0;
        double Hop(string a, string b) => a == b ? 0 : (a == "la" ? 0 : hops[a]) + (b == "la" ? 0 : hops[b]);
        for (var t = 0.0; t < hours * 3600; t += 1)
        {
            foreach (var h in next.Keys.ToList())
                while (next[h] <= t)
                {
                    var rtt = Rtts[rng.Next(Rtts.Length)];
                    if (h == "la")
                    {
                        var id = ++am; conns[id] = new PlayerConn(LinkKind.Wired, ConnPref.Anyone) { Bars = 4, RttMs = rtt };
                        mm.Entry(SimEntry(++node, id, 23), t); local[node] = (t, rtt);
                    }
                    else remote[h].Add((Guid.NewGuid().ToString("N"), ++rnode, (h == "near" ? 2_000_000u : 3_000_000u) + rnode, t, rtt));
                    next[h] += -Math.Log(1 - rng.NextDouble()) * gap[h];
                }
            foreach (var (h, list) in remote)
            {
                unmatched += list.RemoveAll(x => t - x.At > 150);
                mm.IngestTickets(h, list.Where(x => t - x.At >= 10).Select(x =>
                    new FedTicketIn(x.Id, SimEntry(x.Node, x.Am, 23), t - x.At,
                        new[] { new PlayerConn(LinkKind.Wired, ConnPref.Anyone) { Bars = 4, RttMs = x.Rtt } }, Array.Empty<string>())).ToList(), t, 0);
            }
            foreach (var n in local.Keys.Where(n => t - local[n].At > 150).ToList()) { mm.Cancel(n, t); local.Remove(n); unmatched++; }
            foreach (var n in local.Keys.ToList())
            {
                if (!local.ContainsKey(n)) continue;
                mm.Check(n, t);
                foreach (var p in mm.TakeProposals().New)
                {
                    if (!mm.HostPrepareCommit(p.OfferId, t) || mm.HostCommit(p.OfferId, t) is null) continue;
                    var seats = new List<(string Home, double Rtt, double At)>();
                    foreach (var u in p.Local) foreach (var nid in u.NodeIds) if (local.Remove(nid, out var l)) seats.Add(("la", l.Rtt, l.At));
                    foreach (var u in p.Remote)
                    {
                        var list = remote[u.Remote!.Home];
                        var x = list.First(r => r.Id == u.Remote.TicketId);
                        list.Remove(x);
                        seats.Add((u.Remote.Home, x.Rtt, x.At));
                    }
                    double w = 0;
                    for (var i = 0; i < seats.Count; i++)
                        for (var j = i + 1; j < seats.Count; j++)
                            w = Math.Max(w, seats[i].Rtt + seats[j].Rtt + Hop(seats[i].Home, seats[j].Home));
                    worst.Add(w);
                    waits.AddRange(seats.Select(x => t - x.At));
                }
            }
            // purely local rooms (4 of the host's own searches)
            foreach (var n in local.Keys.ToList())
            {
                if (!local.ContainsKey(n)) continue;
                var room = mm.Check(n, t).Room;
                if (room == null || room.Foreign != null && room.Foreign.Count > 0) continue;
                var ms = room.Clients.Select(c => c.Client.NodeId).Where(local.ContainsKey).ToList();
                var r = ms.Select(m => local[m].Rtt).ToList();
                double w = 0;
                for (var i = 0; i < r.Count; i++) for (var j = i + 1; j < r.Count; j++) w = Math.Max(w, r[i] + r[j]);
                worst.Add(w);
                foreach (var m in ms) { waits.Add(t - local[m].At); local.Remove(m); }
            }
        }
        double P(List<double> xs, double q) => xs.Count == 0 ? 0 : xs.OrderBy(x => x).ElementAt((int)Math.Min(xs.Count - 1, Math.Floor(q * xs.Count)));
        return new SimResult(worst.Count, waits.Average(), P(waits, 0.95), waits.Max(), worst.Average(), P(worst, 0.95),
            worst.Count(x => x <= 100) / (double)worst.Count, mm.PingTiebreakPicks, unmatched);
    }

    private void Row(string scenario, string name, List<SimResult> rs) => output.WriteLine(
        $"{scenario,-9} {name,-4} rooms={rs.Sum(r => r.Rooms),5} picks={rs.Sum(r => r.Picks),4} " +
        $"wait mean={rs.Average(r => r.MeanWait),6:0.0}s p95={rs.Average(r => r.P95Wait),6:0.0}s max={rs.Max(r => r.MaxWait),6:0}s | " +
        $"worst-pair mean={rs.Average(r => r.MeanWorst),6:0.0}ms p95={rs.Average(r => r.P95Worst),6:0}ms <=100ms={rs.Average(r => r.ShareUnder100):P0} " +
        $"left={rs.Sum(r => r.Unmatched)}");

    [Fact]
    public void Cross_LowerPingWithoutWaitRegression()
    {
        var on = Enumerable.Range(1, 5).Select(s => RunCross(true, s)).ToList();
        var off = Enumerable.Range(1, 5).Select(s => RunCross(false, s)).ToList();
        Row("cross", "off", off);
        Row("cross", "on", on);
        Assert.True(on.Sum(r => r.Picks) > 0);
        Assert.True(on.Average(r => r.MeanWorst) < off.Average(r => r.MeanWorst));
        Assert.InRange(on.Sum(r => r.Rooms), off.Sum(r => r.Rooms) * 0.98, off.Sum(r => r.Rooms) * 1.02 + 2);
        Assert.True(on.Average(r => r.MeanWait) <= off.Average(r => r.MeanWait) * 1.05 + 1);
        Assert.True(on.Sum(r => r.Unmatched) <= off.Sum(r => r.Unmatched) * 1.05 + 2);
    }

    /// <summary>A purely local queue with trickling arrivals: rooms form at the 4th compatible search, so the tiebreak
    /// rarely has a choice. Asserts only that it costs nothing.</summary>
    [Theory]
    [InlineData("ranked")]
    [InlineData("filtered")]
    public void Local_NoWaitRegression(string scenario)
    {
        var on = Enumerable.Range(1, 5).Select(s => Run(scenario, true, s)).ToList();
        var off = Enumerable.Range(1, 5).Select(s => Run(scenario, false, s)).ToList();
        Row(scenario, "off", off);
        Row(scenario, "on", on);
        Assert.True(on.Average(r => r.MeanWorst) <= off.Average(r => r.MeanWorst) + 2);
        // no wait regression: same rooms within 2 %, mean wait within 5 % (+1 s), no longer worst case beyond the cap
        Assert.InRange(on.Sum(r => r.Rooms), off.Sum(r => r.Rooms) * 0.98, off.Sum(r => r.Rooms) * 1.02 + 2);
        Assert.True(on.Average(r => r.MeanWait) <= off.Average(r => r.MeanWait) * 1.05 + 1);
    }
}
