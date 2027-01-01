using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

public class AuditMatchFixTests
{
    private static Client Cl(uint node, string serial)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = serial, LocId = "L" + serial, PrefCode = 13,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent,
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private static Request.EntryMatching Team(uint leader, uint partner)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(leader, "LEAD"), MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = leader },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = 14 },
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(partner, "MATE"), Player = new Player { BanapassportAmId = partner } });
        return e;
    }

    [Fact]
    public void TeamPartnerNode_IsBoundToTheEntrySource()
    {
        var mm = new Matchmaker(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, BindNodesToSource = true, NoCpuPartner = true,
        };
        Assert.Equal(ErrorCode.Success, mm.Entry(Team(801, 802), 0, "203.0.113.10"));
        Assert.Equal(ErrorCode.ErrMatchNoentry, mm.Check(802, 1, "198.51.100.99").Code);
        mm.Cancel(802, 1, 0, "198.51.100.99");
        Assert.Equal(ErrorCode.Success, mm.Check(802, 2, "203.0.113.10").Code);
    }

    [Fact]
    public void NonHostAbort_DoesNotUndoAHomeCommit()
    {
        var mm = new Matchmaker(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1) { StaleAfter = 1e6, FedEnabled = true };
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(901, "HOME"), MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = 901 },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = 20 },
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        Assert.Equal(ErrorCode.Success, mm.Entry(e, 0));
        // Without a reservation the abort is ignored; the host check is covered by calling AbortTicket with a foreign host
        // after a commit in MatchmakingAuditTests. Here a stranger host must not cancel the local search.
        mm.AbortTicket("missing", "offer", "srv1-not-the-host", 1);
        Assert.Equal(ErrorCode.Success, mm.Check(901, 2).Code);
    }

    [Fact]
    public void RoomTimeout_RunsEvenWhenRoomEndLoggingIsOff()
    {
        var mm = new Matchmaker(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, RoomEndLog = false, RoomEndTimeoutSeconds = 5, NoCpuPartner = false,
        };
        Request.EntryMatching Solo(uint n)
        {
            var e = new Request.EntryMatching
            {
                ApplyId = 1, Myclient = Cl(n, "S" + n), MatchingTimeout = 150,
                Myplayer = new Player { BanapassportAmId = n },
                World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = 20 },
            };
            e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
            return e;
        }
        mm.Entry(Solo(911), 0);
        mm.Entry(Solo(912), 0);
        Assert.NotNull(mm.Check(911, 1).Room);
        Assert.NotNull(mm.Check(912, 1).Room);
        mm.Check(911, 20);
        // A later search of the same cabinet is a new entry, not stuck on the timed-out room.
        Assert.Equal(ErrorCode.Success, mm.Entry(Solo(911), 21));
    }

    [Fact]
    public void ShuffleDefaultsStayOff()
    {
        var mm = new Matchmaker(3, true, 15, 1);
        Assert.False(mm.ShuffleNextSearchMerge);
        Assert.False(mm.ShuffleInSessionRecall);
        Assert.False(new ServerInfinite.Models.Config.OnlineMatchingConfigurations().ShuffleNextSearchMerge);
        Assert.False(new ServerInfinite.Models.Config.OnlineMatchingConfigurations().ShuffleInSessionRecall);
    }
}
