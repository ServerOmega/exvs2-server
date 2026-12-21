using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>
/// CancelMatching for a room no cabinet has CheckMatching'd yet must dissolve the room and return
/// the other units to the search queue. Once any cabinet has fetched the room, cancel-after-match stays.
/// </summary>
public class UnfetchedRoomCancelTests
{
    private uint _node = 2000;

    private static Client Cl(uint node, bool human = true, string loc = "LOC1")
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = human ? $"P{node}" : Matchmaker.NpcSerial, LocId = loc, PrefCode = 13,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = human ? "Y" : "N" });
        return c;
    }

    private Request.EntryMatching Entry(uint world, string sortie = "S", long attr2 = 0, long level = 0, uint timeout = 150)
    {
        var me = ++_node;
        var loc = $"L{me}";
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(me, true, loc), MatchingTimeout = timeout,
            Myplayer = new Player { BanapassportAmId = me },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = attr2 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = level });
        if (sortie == "T")
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(++_node, true, loc), Player = new Player { BanapassportAmId = 9000 + me } });
        return e;
    }

    private static Matchmaker New() => new(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1)
    {
        StaleAfter = 1e6, NoCpuPartner = true, RoomEndLog = true,
    };

    [Fact]
    public void Mix2v2_UnfetchedCancelReturnsOthersToQueueAndNewFourthCompletes()
    {
        var log = new List<string>();
        var mm = New();
        mm.Log = s => log.Add(s);
        var es = Enumerable.Range(0, 4).Select(_ => Entry(23)).ToList();
        foreach (var e in es) Assert.Equal(ErrorCode.Success, mm.Entry(e, 0));

        // The 4th entry formed the room; nobody has CheckMatching'd it yet.
        var cancel = es[0].Myclient.NodeId;
        mm.Cancel(cancel, 0.4);
        Assert.Contains(log, s => s.Contains("UNFETCHED-CANCEL") && s.Contains($"node={cancel}"));
        Assert.DoesNotContain(log, s => s.Contains("cancel-after-match"));

        Assert.Equal(ErrorCode.ErrMatchNoentry, mm.Check(cancel, 1).Code);
        foreach (var e in es.Skip(1))
        {
            var r = mm.Check(e.Myclient.NodeId, 1);
            Assert.Equal(ErrorCode.Success, r.Code);
            Assert.Null(r.Room);
        }

        var fifth = Entry(23);
        Assert.Equal(ErrorCode.Success, mm.Entry(fifth, 2));
        var room = mm.Check(fifth.Myclient.NodeId, 3).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Clients.Count);
        var ids = room.Clients.Select(c => c.Client.NodeId).ToHashSet();
        Assert.DoesNotContain(cancel, ids);
        foreach (var e in es.Skip(1)) Assert.Contains(e.Myclient.NodeId, ids);
        Assert.Contains(fifth.Myclient.NodeId, ids);
    }

    [Fact]
    public void Mix2v2_FetchedRoomKeepsCancelAfterMatchAndOthersStillSeeCanceller()
    {
        var log = new List<string>();
        var mm = New();
        mm.Log = s => log.Add(s);
        var es = Enumerable.Range(0, 4).Select(_ => Entry(23)).ToList();
        foreach (var e in es) Assert.Equal(ErrorCode.Success, mm.Entry(e, 0));

        var fetched = es[1].Myclient.NodeId;
        var first = mm.Check(fetched, 0.5);
        Assert.Equal(ErrorCode.Success, first.Code);
        Assert.NotNull(first.Room);
        Assert.Equal(4, first.Room!.Clients.Count);

        var cancel = es[0].Myclient.NodeId;
        mm.Cancel(cancel, 1);
        Assert.Contains(log, s => s.Contains("cancel-after-match"));
        Assert.DoesNotContain(log, s => s.Contains("UNFETCHED-CANCEL"));

        foreach (var e in es.Skip(2))
        {
            var r = mm.Check(e.Myclient.NodeId, 2);
            Assert.Equal(ErrorCode.Success, r.Code);
            Assert.NotNull(r.Room);
            Assert.Equal(4, r.Room!.Clients.Count);
            Assert.Contains(r.Room.Clients, c => c.Client.NodeId == cancel);
        }
    }

    [Fact]
    public void OneOnOneFes_UnfetchedCancelLeavesTheOtherWaitingUntilANewOpponentArrives()
    {
        var mm = New();
        var a = Entry(20);
        var b = Entry(20);
        Assert.Equal(ErrorCode.Success, mm.Entry(a, 0));
        Assert.Equal(ErrorCode.Success, mm.Entry(b, 0));
        mm.Cancel(a.Myclient.NodeId, 0.2);

        var waiting = mm.Check(b.Myclient.NodeId, 1);
        Assert.Equal(ErrorCode.Success, waiting.Code);
        Assert.Null(waiting.Room);

        var c = Entry(20);
        Assert.Equal(ErrorCode.Success, mm.Entry(c, 2));
        var room = mm.Check(b.Myclient.NodeId, 3).Room;
        Assert.NotNull(room);
        var ids = room!.Clients.Select(x => x.Client.NodeId).ToHashSet();
        Assert.Equal(2, room.Clients.Count);
        Assert.Contains(b.Myclient.NodeId, ids);
        Assert.Contains(c.Myclient.NodeId, ids);
        Assert.DoesNotContain(a.Myclient.NodeId, ids);
    }

    [Fact]
    public void ClassMatch_UnfetchedCancelReturnsOthersAndSameClassFourthCompletes()
    {
        var mm = New();
        var es = Enumerable.Range(0, 4).Select(_ => Entry(13, "S", attr2: 2, level: 3)).ToList();
        foreach (var e in es) Assert.Equal(ErrorCode.Success, mm.Entry(e, 0));
        var cancel = es[3].Myclient.NodeId;
        mm.Cancel(cancel, 0.3);
        foreach (var e in es.Take(3))
        {
            var r = mm.Check(e.Myclient.NodeId, 1);
            Assert.Equal(ErrorCode.Success, r.Code);
            Assert.Null(r.Room);
        }

        var fifth = Entry(13, "S", attr2: 2, level: 3);
        Assert.Equal(ErrorCode.Success, mm.Entry(fifth, 2));
        var room = mm.Check(es[0].Myclient.NodeId, 3).Room;
        Assert.NotNull(room);
        var ids = room!.Clients.Select(c => c.Client.NodeId).ToHashSet();
        Assert.DoesNotContain(cancel, ids);
        Assert.Contains(fifth.Myclient.NodeId, ids);
        Assert.Equal(4, ids.Count);
    }

    private (Matchmaker mm, List<string> log, Request.EntryMatching a, List<Request.EntryMatching> others) RetriedSoloMatched()
    {
        var log = new List<string>();
        var mm = New();
        mm.Log = s => log.Add(s);
        var a = Entry(23);
        Assert.Equal(ErrorCode.Success, mm.Entry(a, 0));
        var retry = ProtoBuf.Serializer.DeepClone(a);
        retry.ApplyId = 2;
        Assert.Equal(ErrorCode.Success, mm.Entry(retry, 1));
        var others = Enumerable.Range(0, 3).Select(_ => Entry(23)).ToList();
        foreach (var e in others) Assert.Equal(ErrorCode.Success, mm.Entry(e, 1));
        Assert.Equal(0, mm.QueueLength);
        return (mm, log, a, others);
    }

    [Fact]
    public void PreviousApplyCancelCannotDissolveTheNewUnfetchedRoom()
    {
        var (mm, log, a, others) = RetriedSoloMatched();

        mm.Cancel(a.Myclient.NodeId, 1.1, applyId: 1);
        Assert.DoesNotContain(log, s => s.Contains("UNFETCHED-CANCEL"));

        var mine = mm.Check(a.Myclient.NodeId, 2);
        Assert.Equal(ErrorCode.Success, mine.Code);
        Assert.NotNull(mine.Room);
        Assert.Equal(4, mine.Room!.Clients.Count);
        foreach (var e in others)
        {
            var r = mm.Check(e.Myclient.NodeId, 2);
            Assert.NotNull(r.Room);
            Assert.Equal(mine.Room.RoomId, r.Room!.RoomId);
        }
    }

    [Fact]
    public void PreviousApplyCancelCannotEndTheNewFetchedRoom()
    {
        var (mm, log, a, others) = RetriedSoloMatched();
        Assert.NotNull(mm.Check(others[0].Myclient.NodeId, 1.05).Room);

        mm.Cancel(a.Myclient.NodeId, 1.1, applyId: 1);
        Assert.DoesNotContain(log, s => s.Contains("cancel-after-match"));
        Assert.NotNull(mm.Check(a.Myclient.NodeId, 2).Room);
    }

    [Fact]
    public void CurrentApplyCancelStillDissolvesTheUnfetchedRoom()
    {
        var (mm, log, a, others) = RetriedSoloMatched();

        mm.Cancel(a.Myclient.NodeId, 1.1, applyId: 2);
        Assert.Contains(log, s => s.Contains("UNFETCHED-CANCEL") && s.Contains($"node={a.Myclient.NodeId}"));
        foreach (var e in others) Assert.Null(mm.Check(e.Myclient.NodeId, 2).Room);
    }

    [Fact]
    public void Team2v2_PartnerCancelWithItsOwnCounterStillDissolvesTheUnfetchedRoom()
    {
        var mm = New();
        var a = Entry(19, "T");
        var b = Entry(19, "T");
        Assert.Equal(ErrorCode.Success, mm.Entry(a, 0));
        Assert.Equal(ErrorCode.Success, mm.Entry(b, 0));

        mm.Cancel(a.Groups[0].Client.NodeId, 0.2, applyId: 7);

        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(a.Myclient.NodeId, 1).Code);
        var waiting = mm.Check(b.Myclient.NodeId, 1);
        Assert.Equal(ErrorCode.Success, waiting.Code);
        Assert.Null(waiting.Room);
    }

    [Fact]
    public void Team2v2_UnfetchedCancelDropsTheCancellingTeamAndReturnsTheOther()
    {
        var mm = New();
        var a = Entry(19, "T");
        var b = Entry(19, "T");
        Assert.Equal(ErrorCode.Success, mm.Entry(a, 0));
        Assert.Equal(ErrorCode.Success, mm.Entry(b, 0));

        // Cancel the partner of team A before anyone fetches.
        var partner = a.Groups[0].Client.NodeId;
        mm.Cancel(partner, 0.2);

        var leader = mm.Check(a.Myclient.NodeId, 1);
        Assert.Equal(ErrorCode.MatchCanceled, leader.Code);
        Assert.Null(leader.Room);

        var waiting = mm.Check(b.Myclient.NodeId, 1);
        Assert.Equal(ErrorCode.Success, waiting.Code);
        Assert.Null(waiting.Room);
        Assert.Null(mm.Check(b.Groups[0].Client.NodeId, 1).Room);

        var c = Entry(19, "T");
        Assert.Equal(ErrorCode.Success, mm.Entry(c, 2));
        var room = mm.Check(b.Myclient.NodeId, 3).Room;
        Assert.NotNull(room);
        var ids = room!.Clients.Select(x => x.Client.NodeId).ToHashSet();
        Assert.Contains(b.Myclient.NodeId, ids);
        Assert.Contains(b.Groups[0].Client.NodeId, ids);
        Assert.Contains(c.Myclient.NodeId, ids);
        Assert.Contains(c.Groups[0].Client.NodeId, ids);
        Assert.DoesNotContain(a.Myclient.NodeId, ids);
        Assert.DoesNotContain(partner, ids);
    }
}
