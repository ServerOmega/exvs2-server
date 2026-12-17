using System.Diagnostics;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;
using Xunit.Abstractions;

namespace Matchmaking.Tests;

// Opt-in micro benchmark of the EntryMatching hot path (not run by default), same shape as StructuredEventBench.
//   SL_BENCH=1 dotnet test Tests/Matchmaking.Tests --filter EntryMatchingBench --logger "console;verbosity=detailed"
public class EntryMatchingBench(ITestOutputHelper output)
{
    [Fact]
    public void EntryMatchingHotPath()
    {
        if (Environment.GetEnvironmentVariable("SL_BENCH") != "1") return;

        // Warm up, then take the fastest of several runs so a single stall does not set the number.
        for (var w = 0; w < 2; w++) Run(8, 4);
        var open = Enumerable.Range(0, 5).Select(_ => Run(8, 4)).Min();
        var filtered = Enumerable.Range(0, 5).Select(_ => Run(8, 4, filters: true)).Min();
        var waiting = Enumerable.Range(0, 5).Select(_ => Run(1, 3, filters: true, blockPoor: true)).Min();
        output.WriteLine($"us/Entry (min of 5): open={open:F2} filters-pass={filtered:F2} three-searching={waiting:F2}");
    }

    /// <summary>Microseconds per Entry. <paramref name="rooms"/> groups of <paramref name="size"/> solos enter one Mix Match queue.</summary>
    private static double Run(int rooms, int size, bool filters = false, bool blockPoor = false)
    {
        var conns = new Dictionary<uint, PlayerConn>();
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, NoCpuPartner = true, PingTiebreak = true,
            ConnFilterEnabled = filters,
            ConnFilterWidenSteps = new double[] { 60, 120 },
            ConnectionOf = am => conns.TryGetValue(am, out var c) ? c : PlayerConn.Default,
        };
        var n = rooms * size;
        var entries = new Request.EntryMatching[n];
        uint node = 20_000;
        for (var i = 0; i < n; i++)
        {
            var am = (uint)(1 + i);
            var poor = blockPoor && i == n - 1;
            conns[am] = new PlayerConn(LinkKind.Wired, ConnPref.Anyone)
            {
                Bars = poor ? 1 : 5,
                MinBars = poor ? 0 : 4,
                RttMs = poor ? 180 : 20,
            };
            entries[i] = Entry(++node, am);
        }
        var sw = Stopwatch.StartNew();
        foreach (var e in entries) mm.Entry(e, 0);
        sw.Stop();
        return sw.Elapsed.TotalMilliseconds * 1000.0 / n;
    }

    private static Request.EntryMatching Entry(uint node, uint am)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, MatchingTimeout = 600,
            Myclient = new Client
            {
                NodeId = node, PcbSerial = "P" + node, LocId = "L" + node, PrefCode = 13,
                NatMappingType = NatMappingType.NmEndpointIndependent,
                NatFilteringType = NatFilteringType.NfEndpointIndependent,
            },
            Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = 23 },
        };
        e.Myclient.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        return e;
    }
}
