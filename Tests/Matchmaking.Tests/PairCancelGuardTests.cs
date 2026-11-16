using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// 21-01 guard (2026-11-16 12:19-12:23 AM PT): a searching all-human duo (PCB_03 node 1258 + partner 1260)
// hit the ~30 s in-game pair timer, the leader sent CancelMatching (apply=3), both cabs black-screened, then
// PCB_03 re-entered as a mix solo on the SAME node 1258 (apply=4, no IssueNodeId) and was placed in a 4-solo
// room with cabs that had fresh nodes. The other three got LiveMonitor 21-01 during loading.
//
// After a pair cancel (or a stale / matching-timeout drop of an unplaced duo), those node ids + serials are
// quarantined from human rooms. A quarantined re-entry is answered WAIT (Success, empty room): that is the
// game's normal "keep polling" reply, so the dirty cab is never placed with others; MATCH_CANCELED is reserved
// for a search that has actually ended (timeout, explicit cancel policy). Quarantine lifts when the cab enters
// with a new node id (IssueNodeId after a clean restart) or after PairCancelQuarantineSeconds (default 180).
public class PairCancelGuardTests
{
    private uint _node = 20000;

    private static Client Cl(uint node, string? serial = null)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = serial ?? $"P{node}", LocId = "JPN0JPN1", PrefCode = 13,
            GlobalIpaddress = "203.0.113.1",
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private static Request.EntryMatching Entry(uint leader, uint? member = null, uint apply = 1, uint world = 23,
        string? serial = null, string? memberSerial = null, uint timeout = 150)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cl(leader, serial), MatchingTimeout = timeout,
            Myplayer = new Player { BanapassportAmId = leader },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        if (member != null)
            e.Groups.Add(new Request.EntryMatching.Group
            {
                Client = Cl(member.Value, memberSerial),
                Player = new Player { BanapassportAmId = member.Value }
            });
        return e;
    }

    /// <summary>Production-like policy (ddf3726 / restored pair VsCpu), quarantine on unless overridden.</summary>
    private static Matchmaker New(List<string>? log = null, double quarantine = 180, double stale = 1e6) =>
        new(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = stale, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3,
            NoCpuPartner = true,
            ContinuePairMode = Matchmaker.ContinuePairPolicy.VsCpu,
            ContinuePairSeconds = 12,
            ContinuePairScope = Matchmaker.ContinuePairScopeKind.AnyDuo,
            CpuPartnerCancelSeconds = 5,
            PlaceCpuPartnerTeams = true,
            SoloPairVsCpuSeconds = 0,
            PairNeverCpu = false,
            PairCpuFallbackSeconds = -1,
            PairCancelQuarantineSeconds = quarantine,
            Log = log == null ? null : log.Add,
        };

    private static void AssertWaiting((ErrorCode Code, Matchmaker.Room? Room, uint ApplyId) r)
    {
        Assert.Equal(ErrorCode.Success, r.Code);
        Assert.Null(r.Room);
    }

    [Fact]
    public void Defaults_quarantine_pairs_for_180s()
    {
        var mm = new Matchmaker(3, true, 15, 1);
        Assert.Equal(180, mm.PairCancelQuarantineSeconds);
    }

    [Fact]
    public void Cancelled_pair_reentering_on_the_same_node_is_held_and_not_placed_with_fresh_cabs()
    {
        var log = new List<string>();
        var mm = New(log);
        const uint leader = 1258, partner = 1260;
        mm.Entry(Entry(leader, partner, apply: 3, serial: "PCB_03", memberSerial: "PCB_14"), 0, "192.168.1.71");
        AssertWaiting(mm.Check(leader, 3));
        mm.Cancel(leader, 30, applyId: 3, sourceIp: "192.168.1.71");
        Assert.Contains(log, l => l.StartsWith("QUARANTINE add node=1258 serial=PCB_03") && l.Contains("cancelled by node 1258"));
        Assert.Contains(log, l => l.StartsWith("QUARANTINE add node=1260 serial=PCB_14"));

        // dirty re-entry: same node, new apply, no IssueNodeId (the 12:19 AM PT case)
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(leader, apply: 4, serial: "PCB_03"), 150, "192.168.1.71"));
        Assert.Contains(log, l => l.StartsWith("QUARANTINE hold node=1258 serial=PCB_03") && l.Contains("answer=WAIT"));
        AssertWaiting(mm.Check(leader, 151));

        // four cabs with fresh nodes can still make a 4-human room that does not include the dirty node
        var fresh = Enumerable.Range(0, 4).Select(_ => _node += 2).ToList();
        foreach (var id in fresh)
            Assert.Equal(ErrorCode.Success, mm.Entry(Entry(id), 152));
        var room = mm.Check(fresh[0], 153).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.DoesNotContain(room.Clients, c => c.Client.NodeId == leader || c.Client.NodeId == partner);
        AssertWaiting(mm.Check(leader, 154));
    }

    [Fact]
    public void Partner_of_the_cancelled_pair_is_also_held_on_the_same_node()
    {
        var mm = New();
        const uint leader = 1258, partner = 1260;
        mm.Entry(Entry(leader, partner, apply: 3, serial: "PCB_03", memberSerial: "PCB_14"), 0);
        mm.Cancel(leader, 30, applyId: 3);
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(partner, apply: 4, serial: "PCB_14"), 40));
        AssertWaiting(mm.Check(partner, 41));
        var fresh = Enumerable.Range(0, 4).Select(_ => _node += 2).ToList();
        foreach (var id in fresh) mm.Entry(Entry(id), 42);
        var room = mm.Check(fresh[0], 43).Room!;
        Assert.DoesNotContain(room.Clients, c => c.Client.NodeId == partner);
        AssertWaiting(mm.Check(partner, 44));
    }

    [Fact]
    public void A_new_node_after_IssueNodeId_clears_quarantine_and_the_cab_can_match()
    {
        var log = new List<string>();
        var mm = New(log);
        const uint leader = 1258, partner = 1260;
        mm.Entry(Entry(leader, partner, apply: 3, serial: "PCB_03", memberSerial: "PCB_14"), 0);
        mm.Cancel(leader, 30, applyId: 3);
        mm.RegisterIssued(new uint[] { 2000, 2001 });
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(2000, apply: 5, serial: "PCB_03"), 40));
        Assert.Contains(log, l => l.StartsWith("QUARANTINE clear node=1258 serial=PCB_03 reason=IssueNodeId"));
        var fresh = Enumerable.Range(0, 3).Select(_ => _node += 2).ToList();
        foreach (var id in fresh) mm.Entry(Entry(id), 41);
        var room = mm.Check(2000, 42).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.Contains(room.Clients, c => c.Client.NodeId == 2000 && c.Client.PcbSerial == "PCB_03");
    }

    [Fact]
    public void Quarantine_expires_after_configured_seconds_and_the_same_node_can_then_match()
    {
        var log = new List<string>();
        var mm = New(log, quarantine: 180);
        const uint leader = 1258, partner = 1260;
        mm.Entry(Entry(leader, partner, apply: 3, serial: "PCB_03", memberSerial: "PCB_14"), 0);
        mm.Cancel(leader, 30, applyId: 3);
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(leader, apply: 4, serial: "PCB_03", timeout: 400), 40));
        AssertWaiting(mm.Check(leader, 41));
        // still held just before expiry
        AssertWaiting(mm.Check(leader, 209));
        var fresh = Enumerable.Range(0, 3).Select(_ => _node += 2).ToList();
        foreach (var id in fresh) mm.Entry(Entry(id), 211);
        var room = mm.Check(leader, 212).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.Contains(room.Clients, c => c.Client.NodeId == leader);
        Assert.Contains(log, l => l.StartsWith("QUARANTINE clear node=1258 serial=PCB_03 reason=timeout"));
    }

    [Fact]
    public void Zero_disables_the_guard_so_a_same_node_reentry_is_placed()
    {
        var mm = New(quarantine: 0);
        const uint leader = 1258, partner = 1260;
        mm.Entry(Entry(leader, partner, apply: 3, serial: "PCB_03", memberSerial: "PCB_14"), 0);
        mm.Cancel(leader, 30, applyId: 3);
        mm.Entry(Entry(leader, apply: 4, serial: "PCB_03"), 40);
        var fresh = Enumerable.Range(0, 3).Select(_ => _node += 2).ToList();
        foreach (var id in fresh) mm.Entry(Entry(id), 41);
        var room = mm.Check(leader, 42).Room;
        Assert.NotNull(room);
        Assert.Contains(room.Clients, c => c.Client.NodeId == leader);
    }

    [Fact]
    public void Negative_timeout_does_not_expire_but_a_new_node_still_clears()
    {
        var log = new List<string>();
        var mm = New(log, quarantine: -1);
        const uint leader = 1258, partner = 1260;
        mm.Entry(Entry(leader, partner, apply: 3, serial: "PCB_03", memberSerial: "PCB_14"), 0);
        mm.Cancel(leader, 30, applyId: 3);
        Assert.Contains(log, l => l.Contains("seconds=until-new-node"));
        mm.Entry(Entry(leader, apply: 4, serial: "PCB_03", timeout: 1000), 40);
        AssertWaiting(mm.Check(leader, 250));   // well past 180 s
        mm.Entry(Entry(3000, apply: 5, serial: "PCB_03"), 251);
        Assert.Contains(log, l => l.StartsWith("QUARANTINE clear node=1258 serial=PCB_03 reason=new-node"));
        var fresh = Enumerable.Range(0, 3).Select(_ => _node += 2).ToList();
        foreach (var id in fresh) mm.Entry(Entry(id), 252);
        var room = mm.Check(3000, 253).Room;
        Assert.NotNull(room);
        Assert.Contains(room.Clients, c => c.Client.NodeId == 3000);
    }

    [Fact]
    public void A_solo_cancel_is_not_quarantined()
    {
        var log = new List<string>();
        var mm = New(log);
        const uint solo = 1300;
        mm.Entry(Entry(solo, apply: 1, serial: "PCB_02"), 0);
        mm.Cancel(solo, 5, applyId: 1);
        Assert.DoesNotContain(log, l => l.StartsWith("QUARANTINE"));
        mm.Entry(Entry(solo, apply: 2, serial: "PCB_02"), 6);
        var fresh = Enumerable.Range(0, 3).Select(_ => _node += 2).ToList();
        foreach (var id in fresh) mm.Entry(Entry(id), 7);
        var room = mm.Check(solo, 8).Room;
        Assert.NotNull(room);
        Assert.Contains(room.Clients, c => c.Client.NodeId == solo);
    }

    [Fact]
    public void Stale_drop_of_a_duo_also_quarantines_the_same_nodes()
    {
        var log = new List<string>();
        var mm = New(log, stale: 20);
        const uint leader = 1400, partner = 1402;
        mm.Entry(Entry(leader, partner, serial: "PCB_15", memberSerial: "PCB_14"), 0);
        mm.Check(leader, 3);
        // a later solo entry sweeps the stale duo
        mm.Entry(Entry(_node += 2), 30);
        Assert.Contains(log, l => l.StartsWith("QUARANTINE add node=1400 serial=PCB_15") && l.Contains("stopped polling"));
        mm.Entry(Entry(leader, apply: 2, serial: "PCB_15"), 31);
        AssertWaiting(mm.Check(leader, 32));
    }

    [Fact]
    public void Matching_timeout_of_a_duo_quarantines_until_a_new_node()
    {
        var log = new List<string>();
        var mm = New(log);
        mm.ContinuePairMode = Matchmaker.ContinuePairPolicy.Off;   // otherwise VsCpu would seat them at 12s
        const uint leader = 1500, partner = 1502;
        mm.Entry(Entry(leader, partner, serial: "PCB_03", memberSerial: "PCB_14", timeout: 40), 0);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(leader, 41).Code);
        Assert.Contains(log, l => l.StartsWith("QUARANTINE add node=1500") && l.Contains("matching timeout"));
        mm.Entry(Entry(leader, apply: 2, serial: "PCB_03"), 42);
        AssertWaiting(mm.Check(leader, 43));
    }

    [Fact]
    public void A_replaced_search_with_a_new_apply_id_is_not_quarantined()
    {
        // re-entry of the same waiting duo with a new apply_id must still be able to form a room
        var mm = New();
        uint a = _node += 2, b = _node += 2;
        mm.Entry(Entry(a, b, apply: 1), 0);
        mm.Entry(Entry(a, b, apply: 2), 5);   // drops the old unit as "replaced by re-entry"
        var fresh = Enumerable.Range(0, 2).Select(_ => _node += 2).ToList();
        foreach (var id in fresh) mm.Entry(Entry(id), 6);
        var room = mm.Check(a, 7).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.Contains(room.Clients, c => c.Client.NodeId == a);
    }
}
