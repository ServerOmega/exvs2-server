using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// results-hang fix #1 (analysis/results-hang-fixes.md section 4.1): HumansVsCpu. Fake entries only.
public class HangFixTests
{
    private static Client Cl(uint node, bool human = true)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = human ? $"P{node}" : Matchmaker.NpcSerial, LocId = $"L{node}", PrefCode = 13,
            GlobalIpaddress = "203.0.113.1", NatMappingType = NatMappingType.NmEndpointIndependent,
            NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = human ? "Y" : "N" });
        return c;
    }

    private static Request.EntryMatching Solo(uint node, uint world = 23, uint? partner = null, bool cpuPartner = false)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(node), MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = node },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        if (partner != null)
            e.Groups.Add(new Request.EntryMatching.Group
            {
                Client = Cl(partner.Value, !cpuPartner), Player = new Player { BanapassportAmId = cpuPartner ? 0 : partner.Value }
            });
        return e;
    }

    private static Matchmaker New(bool on = true, List<string>? log = null) =>
        new(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, HumansVsCpu = on, Realms = null, Log = log == null ? null : log.Add
        };

    [Fact]
    public void OffByDefault()
    {
        Assert.False(new Matchmaker().HumansVsCpu);
        var mm = New(on: false);
        mm.Entry(Solo(1100), 0); mm.Entry(Solo(1102), 0);
        var room = mm.Check(1100, 31).Room!;
        Assert.Equal(2, room.Clients.Count);
        Assert.NotEqual(room.Clients[0].GroupId, room.Clients[1].GroupId);   // unchanged: 1v1
    }

    [Fact]
    public void TwoSolosBecomeTeammatesAgainstTwoStandIns()
    {
        var log = new List<string>();
        var mm = New(log: log);
        mm.RegisterIssued(new uint[] { 1100, 1101 });
        mm.RegisterIssued(new uint[] { 1102, 1103 });
        mm.Entry(Solo(1100), 0); mm.Entry(Solo(1102), 0);
        Assert.Null(mm.Check(1100, 10).Room);                     // waits FillAfter for a real 2v2 first
        var room = mm.Check(1100, 31).Room!;
        Assert.Equal(4, room.Clients.Count);
        Assert.Equal(new uint[] { 1100, 1102 }, room.Clients.Where(c => c.GroupId == 0).Select(c => c.Client.NodeId));
        var cpu = room.Clients.Where(c => c.GroupId == 1).ToList();
        Assert.Equal(new uint[] { 1101, 1103 }, cpu.Select(c => c.Client.NodeId));
        Assert.All(cpu, c =>
        {
            Assert.False(Matchmaker.Unit.IsHuman(c.Client));
            Assert.Equal(Matchmaker.NpcSerial, c.Client.PcbSerial);
            Assert.Equal("0.0.0.0", c.Client.GlobalIpaddress);
        });
        Assert.Equal(2, room.Humans);
        Assert.Same(room, mm.Check(1102, 31).Room);               // both cabinets get the same list
        Assert.Contains(log, l => l.Contains("humans-vs-cpu"));
    }

    [Fact]
    public void LoneTwoHumanTeamPlaysTwoStandIns()
    {
        var mm = New();
        mm.RegisterIssued(new uint[] { 1200, 1201 });
        mm.RegisterIssued(new uint[] { 1202, 1203 });
        mm.Entry(Solo(1200, partner: 1202), 0);
        Assert.Null(mm.Check(1200, 10).Room);
        var room = mm.Check(1200, 31).Room!;
        Assert.Equal(new uint[] { 1200, 1202 }, room.Clients.Where(c => c.GroupId == 0).Select(c => c.Client.NodeId));
        Assert.Equal(new uint[] { 1201, 1203 }, room.Clients.Where(c => c.GroupId == 1).Select(c => c.Client.NodeId));
        Assert.Same(room, mm.Check(1202, 31).Room);
    }

    [Fact]
    public void LoneTeamWithoutTheFlagNeverMatches()
    {
        var mm = New(on: false);
        mm.Entry(Solo(1200, partner: 1202), 0);
        Assert.Null(mm.Check(1200, 60).Room);
    }

    [Fact]
    public void LoneTeamVsCpuGivesTheTeamItsOwnRoom()
    {
        Assert.False(new Matchmaker().LoneTeamVsCpu);
        var log = new List<string>();
        var mm = New(on: false, log: log);
        mm.LoneTeamVsCpu = true;
        mm.Entry(Solo(1500, partner: 1502), 0);
        Assert.Null(mm.Check(1500, 10).Room);                     // still waits FillAfter for opponents
        var room = mm.Check(1500, 31).Room!;
        Assert.Equal(new uint[] { 1500, 1502 }, room.Clients.Select(c => c.Client.NodeId));
        Assert.All(room.Clients, c => Assert.Equal(0u, c.GroupId));
        Assert.All(room.Clients, c => Assert.True(Matchmaker.Unit.IsHuman(c.Client)));
        Assert.Equal(2, room.Humans);
        Assert.Same(room, mm.Check(1502, 31).Room);
        Assert.Contains(log, l => l.Contains("lone-team-vs-cpu"));

        // a team with a CPU partner entry, or a team that has a compatible opponent, is unchanged
        var m2 = New(on: false); m2.LoneTeamVsCpu = true;
        m2.Entry(Solo(1600, partner: 1601, cpuPartner: true), 0);
        Assert.Null(m2.Check(1600, 60).Room);
        var m3 = New(on: false); m3.LoneTeamVsCpu = true;
        m3.Entry(Solo(1700, partner: 1702), 0); m3.Entry(Solo(1704), 0);
        var r3 = m3.Check(1700, 31).Room!;
        Assert.NotEqual(r3.Clients.Single(c => c.Client.NodeId == 1700).GroupId, r3.Clients.Single(c => c.Client.NodeId == 1704).GroupId);
    }

    [Fact]
    public void FullRoomsAndThreeHumanRoomsAreUnchanged()
    {
        var mm = New();
        foreach (var n in new uint[] { 1300, 1302, 1304, 1306 }) mm.Entry(Solo(n), 0);
        var r4 = mm.Check(1300, 1).Room!;
        Assert.Equal(4, r4.Clients.Count);
        Assert.All(r4.Clients, c => Assert.True(Matchmaker.Unit.IsHuman(c.Client)));
        Assert.Equal(2, r4.Clients.Count(c => c.GroupId == 0));

        var m3 = New();
        m3.Entry(Solo(1400, partner: 1402), 0); m3.Entry(Solo(1404), 0);   // 2-human team + solo
        var r3 = m3.Check(1400, 31).Room!;
        var solo = r3.Clients.Single(c => c.Client.NodeId == 1404);
        Assert.NotEqual(r3.Clients.Single(c => c.Client.NodeId == 1400).GroupId, solo.GroupId);
    }

    [Fact]
    public void CpuPartnerTeamsAreNotRegrouped()
    {
        // a cabinet that brought its own CPU partner ("N") keeps its layout: no humans-vs-cpu room
        var mm = New();
        mm.Entry(Solo(1500, partner: 1501, cpuPartner: true), 0); mm.Entry(Solo(1502), 0);
        var room = mm.Check(1502, 31).Room!;
        Assert.NotEqual(room.Clients.Single(c => c.Client.NodeId == 1500).GroupId,
                        room.Clients.Single(c => c.Client.NodeId == 1502).GroupId);
    }

    [Fact]
    public void StandInIdsNeverCollideWithHumans()
    {
        // no IssueNodeId batch known (server restart): id + 1, unless a human holds it -> fall back to the 1v1
        var mm = New();
        mm.Entry(Solo(2000), 0); mm.Entry(Solo(2001), 0);
        var room = mm.Check(2000, 31).Room!;
        var ids = room.Clients.Select(c => c.Client.NodeId).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.DoesNotContain(room.Clients, c => c.Client.NodeId == 2001 && !Matchmaker.Unit.IsHuman(c.Client));
    }
}
