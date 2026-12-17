using System.Diagnostics;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;
using Xunit.Abstractions;

namespace Matchmaking.Tests;

/// <summary>
/// A short in-process sample of EntryMatching cost. Not a pass/fail budget: the numbers are printed
/// so a change on the match path can be compared. It does not open sockets or touch a database.
/// </summary>
public class OperatorHotPathBench
{
    private readonly ITestOutputHelper _out;
    public OperatorHotPathBench(ITestOutputHelper output) => _out = output;

    [Fact]
    public void EntryMatching_Sample_Stays_Off_The_Database()
    {
        var mm = new Matchmaker(fillAfter: 9999, allowPartial: false, softWait: 0, seed: 1) { StaleAfter = 1e9, NoCpuPartner = true };
        const int n = 400;
        var entries = new Request.EntryMatching[n];
        for (var i = 0; i < n; i++) entries[i] = Solo((uint)(80000 + i * 2));

        var proc = Process.GetCurrentProcess();
        var cpu = proc.TotalProcessorTime;
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < n; i++)
            Assert.Equal(ErrorCode.Success, mm.Entry(entries[i], i * 0.01, "203.0.113.10"));
        sw.Stop();
        var cpuMs = (proc.TotalProcessorTime - cpu).TotalMilliseconds;
        _out.WriteLine($"entries={n} elapsedMs={sw.Elapsed.TotalMilliseconds:0.0} cpuMs={cpuMs:0.0} perEntryUs={sw.Elapsed.TotalMilliseconds * 1000 / n:0.0}");
        Assert.True(sw.Elapsed.TotalSeconds < 5, "400 entries took more than 5 seconds");
    }

    private static Request.EntryMatching Solo(uint node)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1,
            Myclient = new Client
            {
                NodeId = node, PcbSerial = "SIM" + node, LocId = "JPN0JPN1", PrefCode = 13,
                GlobalIpaddress = "203.0.113.10", GlobalPort = 50000,
                NatMappingType = NatMappingType.NmEndpointIndependent,
                NatFilteringType = NatFilteringType.NfEndpointIndependent,
            },
            MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = node },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = 14 },
        };
        e.Myclient.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        return e;
    }
}
