using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;
using Xunit.Abstractions;

namespace Matchmaking.Tests;

// [exvs2-lobbies 2026-11-29] Local simulation of ping-aware pairing vs plain FIFO (tiebreak off in both arms).
// Two latency clusters (20 ms / 150 ms). Burst arrivals alternate near/far so FIFO mixes; ping-aware should still
// form same-cluster rooms. Trickle measures wait vs ping. One Check starts TryMatch; every waiting node is then
// collected if it got a room.
// Prints a table (dotnet test --filter PingAwarePairingSimTests --logger "console;verbosity=detailed").
public class PingAwarePairingSimTests(ITestOutputHelper output)
{
    private sealed record SimResult(int Rooms, double MeanWait, double P95Wait, double MaxWait, double MeanWorst, double P95Worst,
        double ShareUnder100, int Defers, int Unmatched);

    private static SimResult Run(string scenario, bool aware, int seed, double hours = 1)
    {
        var rng = new Random(seed);
        var conns = new Dictionary<uint, PlayerConn>();
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: seed)
        {
            StaleAfter = 1e6, ConnectionOf = am => conns.TryGetValue(am, out var c) ? c : PlayerConn.Default,
            PingTiebreak = false, NoCpuPartner = true,
        };
        if (aware)
        {
            mm.PingAwarePairing = true;
            mm.PingAwareStartMs = 80;
            mm.PingAwareRelaxMsPerSecond = 4;
            mm.PingAwareMaxWaitSeconds = 45;
        }
        var waiting = new Dictionary<uint, (double At, double Rtt)>();
        var waits = new List<double>();
        var worst = new List<double>();
        uint node = 20_000, am = 0;
        var end = hours * 3600;
        var next = 0.0;
        for (var t = 0.0; t < end; t += 1)
        {
            if (scenario == "burst")
            {
                if (t >= next)
                {
                    // alternate near/far: FIFO's first four are mixed (worst 300); ping-aware still clusters
                    for (var i = 0; i < 8; i++) Arrive(i % 2 == 0 ? 20 : 150, t);
                    next = t + 40;
                }
            }
            else
            {
                while (next <= t)
                {
                    Arrive(rng.NextDouble() < 0.5 ? 20 : 150, t);
                    next += -Math.Log(1 - rng.NextDouble()) * 6.0;
                }
            }

            if (waiting.Count == 0) continue;
            mm.Check(waiting.Keys.First(), t);   // TryMatch covers the whole queue
            foreach (var n in waiting.Keys.ToList())
            {
                if (!waiting.ContainsKey(n)) continue;
                if (t - waiting[n].At > 150) { mm.Cancel(n, t); waiting.Remove(n); continue; }
                var room = mm.Check(n, t).Room;
                if (room == null) continue;
                var members = room.Clients.Select(c => c.Client.NodeId).Where(waiting.ContainsKey).ToList();
                if (members.Count == 0) { waiting.Remove(n); continue; }
                var r = members.Select(m => waiting[m].Rtt).ToList();
                double w = 0;
                for (var i = 0; i < r.Count; i++)
                    for (var j = i + 1; j < r.Count; j++)
                        w = Math.Max(w, r[i] + r[j]);
                worst.Add(w);
                foreach (var m in members) { waits.Add(t - waiting[m].At); waiting.Remove(m); }
            }
        }

        void Arrive(double rtt, double t)
        {
            var id = ++am;
            conns[id] = new PlayerConn(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = rtt };
            var e = new Request.EntryMatching
            {
                ApplyId = 1, MatchingTimeout = 600, Myplayer = new Player { BanapassportAmId = id },
                Myclient = new Client
                {
                    NodeId = ++node, PcbSerial = $"P{node}", LocId = $"L{node}", PrefCode = 13,
                    NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
                },
                World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = 23 }
            };
            e.Myclient.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
            e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
            e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
            e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
            mm.Entry(e, t);
            waiting[node] = (t, rtt);
        }

        double P(List<double> xs, double q) => xs.Count == 0 ? 0 : xs.OrderBy(x => x).ElementAt((int)Math.Min(xs.Count - 1, Math.Floor(q * xs.Count)));
        return new SimResult(worst.Count, waits.Count == 0 ? 0 : waits.Average(), waits.Count == 0 ? 0 : P(waits, 0.95),
            waits.Count == 0 ? 0 : waits.Max(), worst.Count == 0 ? 0 : worst.Average(), worst.Count == 0 ? 0 : P(worst, 0.95),
            worst.Count == 0 ? 0 : worst.Count(x => x <= 100) / (double)worst.Count, mm.PingAwareDefers, waiting.Count);
    }

    private void Row(string scenario, string name, List<SimResult> rs) => output.WriteLine(
        $"{scenario,-7} {name,-4} rooms={rs.Sum(r => r.Rooms),5} defers={rs.Sum(r => r.Defers),6} " +
        $"wait mean={rs.Average(r => r.MeanWait),6:0.0}s p95={rs.Average(r => r.P95Wait),6:0.0}s max={rs.Max(r => r.MaxWait),6:0}s | " +
        $"worst-pair mean={rs.Average(r => r.MeanWorst),6:0.0}ms p95={rs.Average(r => r.P95Worst),6:0}ms <=100ms={rs.Average(r => r.ShareUnder100):P0} " +
        $"left={rs.Sum(r => r.Unmatched)}");

    [Theory]
    [InlineData("burst")]
    [InlineData("trickle")]
    public void WaitTimeVersusPing(string scenario)
    {
        var on = Enumerable.Range(1, 5).Select(s => Run(scenario, true, s)).ToList();
        var off = Enumerable.Range(1, 5).Select(s => Run(scenario, false, s)).ToList();
        Row(scenario, "off", off);
        Row(scenario, "on", on);
        Assert.True(on.Sum(r => r.Rooms) > 0);
        Assert.True(off.Sum(r => r.Rooms) > 0);
        Assert.True(on.Average(r => r.MeanWorst) < off.Average(r => r.MeanWorst));
        Assert.True(on.Average(r => r.ShareUnder100) > off.Average(r => r.ShareUnder100));
        if (scenario == "burst")
        {
            // alternating arrivals: FIFO mixes (0 % under 100); ping-aware still makes the 40 ms near rooms (~50 %)
            Assert.True(on.Average(r => r.ShareUnder100) >= 0.45);
            Assert.True(off.Average(r => r.ShareUnder100) <= 0.05);
            Assert.True(on.Average(r => r.MeanWait) <= 5);
        }
        else
        {
            // remotes match once four remotes are queued (2*RTT floor); leftover is a partial last group
            Assert.True(on.Sum(r => r.Unmatched) <= 32);
        }
    }
}
