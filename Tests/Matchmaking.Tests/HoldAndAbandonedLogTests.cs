using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>
/// Logging-only: the "waiting for 4 humans" line must count every compatible searcher in the bucket,
/// and IssueNodeId must not mark other cabinets in a leftover room as abandoned-reregister.
/// </summary>
public class HoldAndAbandonedLogTests
{
    private uint _node = 61000;

    private Client Cl(uint node, string ip)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"HL{node}", LocId = $"L{node}", PrefCode = 13,
            GlobalIpaddress = ip,
            NatMappingType = NatMappingType.NmEndpointIndependent,
            NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private Request.EntryMatching Solo(uint world, string ip, uint apply = 1)
    {
        var me = _node += 2;
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cl(me, ip), MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = me },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        return e;
    }

    private static Matchmaker HoldMm(List<string> log, bool noCpu = true, bool shuffleHold = false) =>
        new(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3,
            NoCpuPartner = noCpu, ShuffleHoldForMerge = shuffleHold, RoomEndLog = true, Log = log.Add,
        };

    private static IEnumerable<string> Holds(List<string> log, string tag) =>
        log.Where(l => l.StartsWith(tag) && l.Contains("compatible-humans="));

    [Theory]
    [InlineData(23u, true, false, "NOCPU hold")]
    [InlineData(13u, true, false, "NOCPU hold")]
    [InlineData(23u, false, true, "SHUFFLE hold")]
    public void Three_searchers_each_log_three_of_four(uint world, bool noCpu, bool shuffleHold, string tag)
    {
        var log = new List<string>();
        var mm = HoldMm(log, noCpu, shuffleHold);
        var a = Solo(world, "203.0.113.1");
        var b = Solo(world, "203.0.113.2");
        var c = Solo(world, "203.0.113.3");
        mm.Entry(a, 0);
        mm.Entry(b, 1);
        mm.Entry(c, 2);
        Assert.Null(mm.Check(a.Myclient.NodeId, 10).Room);
        var lines = Holds(log, tag).ToList();
        Assert.True(lines.Count >= 3, string.Join("\n", log));
        Assert.All(lines, l => Assert.Contains("compatible-humans=3/4", l));
        Assert.DoesNotContain(lines, l => l.Contains("compatible-humans=1/4"));
        Assert.DoesNotContain(lines, l => l.Contains("compatible-humans=2/4"));
    }

    [Fact]
    public void Two_shuffle_searchers_both_log_two_of_four()
    {
        var log = new List<string>();
        var mm = HoldMm(log, noCpu: false, shuffleHold: true);
        var a = Solo(23, "203.0.113.1");
        var b = Solo(23, "203.0.113.2");
        mm.Entry(a, 0);
        mm.Entry(b, 1);
        Assert.Null(mm.Check(a.Myclient.NodeId, 10).Room);
        var lines = Holds(log, "SHUFFLE hold").ToList();
        Assert.True(lines.Count >= 2, string.Join("\n", log));
        Assert.All(lines, l => Assert.Contains("compatible-humans=2/4", l));
        Assert.DoesNotContain(lines, l => l.Contains("compatible-humans=1/4"));
    }

    [Fact]
    public void IssueNodeId_marks_only_the_same_ip_as_abandoned_reregister()
    {
        var log = new List<string>();
        var mm = HoldMm(log);
        var ips = new[] { "203.0.113.1", "203.0.113.2", "203.0.113.3", "203.0.113.4" };
        var entries = ips.Select(ip => Solo(23, ip)).ToArray();
        foreach (var e in entries) mm.Entry(e, 0);
        var room = mm.Check(entries[0].Myclient.NodeId, 0.2).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        foreach (var e in entries) mm.Check(e.Myclient.NodeId, 0.3);
        var id = room.RoomId;
        var a = entries[0].Myclient.NodeId;
        var b = entries[1].Myclient.NodeId;
        // After MatchedKeep (60 s) Sweep drops the live units without RoomEnd, leaving a leftover room.
        var later = 0.3 + 61;
        Assert.NotEqual(id, mm.Check(a + 9999, later).Room?.RoomId ?? 0);
        mm.RegisterIssued(new uint[] { a + 1000, a + 1001 }, ips[0], later);

        var abandoned = log.Where(l => l.Contains("abandoned-reregister") && l.Contains($"room={id}")).ToList();
        Assert.Contains(abandoned, l => l.Contains($"node={a}"));
        Assert.DoesNotContain(abandoned, l => l.Contains($"node={b}"));
        Assert.DoesNotContain(abandoned, l => l.Contains($"node={entries[2].Myclient.NodeId}"));
        Assert.DoesNotContain(abandoned, l => l.Contains($"node={entries[3].Myclient.NodeId}"));
        Assert.DoesNotContain(log, l => l.StartsWith("ROOM-SUMMARY") && l.Contains($"room={id}"));

        // the other cabinet's next search is a re-entry, not an abandoned close
        var again = Solo(23, ips[1], apply: 2);
        again.Myclient.NodeId = b;
        again.Myclient.PcbSerial = entries[1].Myclient.PcbSerial;
        again.Myplayer.BanapassportAmId = b;
        Assert.Equal(ErrorCode.Success, mm.Entry(again, later + 1));
        Assert.Contains(log, l => l.Contains($"ROOM-END room={id}") && l.Contains($"node={b}") && l.Contains("reason=reentry"));
        Assert.DoesNotContain(log, l => l.Contains($"node={b}") && l.Contains("abandoned-reregister"));
    }
}
