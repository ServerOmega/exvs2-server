using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [2026-11-22 bug hunt] disconnects probe "pair: partner stops polling": the pair was matched against CPUs while the
// partner had been silent for 15 s (StaleAfter 20 s would have dropped it 2 s later) -> a room with a ghost partner.
public class MatchFreshTests
{
    private static Client Cl(uint node)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"P{node}", LocId = $"L{node}", PrefCode = 13, GlobalIpaddress = "203.0.113.1",
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private static Request.EntryMatching Pair(uint leader, uint partner)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(leader), MatchingTimeout = 150, Myplayer = new Player { BanapassportAmId = leader },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = 23 }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(partner), Player = new Player { BanapassportAmId = partner } });
        return e;
    }

    private static Matchmaker New(double fresh) =>
        new(fillAfter: 15, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 20, HumansVsCpu = true, Realms = null, MatchFresh = fresh,
        };

    private static Matchmaker.Room? PollLeaderUntil(Matchmaker mm, double from, double to)
    {
        for (var t = from; t <= to; t += 3)
            if (mm.Check(1100, t).Room is { } r) return r;
        return null;
    }

    [Fact]
    public void OffByDefault() => Assert.Equal(0, new Matchmaker().MatchFresh);

    [Fact]
    public void WithoutTheGateASilentPartnerIsMatchedAsAGhost()
    {
        var mm = New(fresh: 0);
        mm.RegisterIssued(new uint[] { 1100, 1101 }); mm.RegisterIssued(new uint[] { 1102, 1103 });
        mm.Entry(Pair(1100, 1102), 0);
        mm.Check(1102, 1);   // partner polls once, then its cabinet goes away
        Assert.NotNull(PollLeaderUntil(mm, 1, 19));
    }

    [Fact]
    public void ASilentPartnerHoldsThePairBackUntilItPollsAgain()
    {
        var mm = New(fresh: 10);
        mm.RegisterIssued(new uint[] { 1100, 1101 }); mm.RegisterIssued(new uint[] { 1102, 1103 });
        mm.Entry(Pair(1100, 1102), 0);
        mm.Check(1102, 1);
        Assert.Null(PollLeaderUntil(mm, 1, 19));
        // it comes back before StaleAfter: matched on the next poll
        mm.Check(1102, 19.5);
        Assert.NotNull(mm.Check(1100, 19.6).Room);
    }

    [Fact]
    public void APartnerThatKeepsPollingIsNotHeldBack()
    {
        var mm = New(fresh: 10);
        mm.RegisterIssued(new uint[] { 1100, 1101 }); mm.RegisterIssued(new uint[] { 1102, 1103 });
        mm.Entry(Pair(1100, 1102), 0);
        Matchmaker.Room? room = null;
        for (var t = 1.0; t <= 19 && room == null; t += 3)
        {
            mm.Check(1102, t);
            room = mm.Check(1100, t + 0.1).Room;
        }
        Assert.NotNull(room);
    }

    [Fact]
    public void ASilentPartnerIsStillDroppedAtStaleAfter()
    {
        var mm = New(fresh: 10);
        mm.RegisterIssued(new uint[] { 1100, 1101 }); mm.RegisterIssued(new uint[] { 1102, 1103 });
        mm.Entry(Pair(1100, 1102), 0);
        mm.Check(1102, 1);
        Assert.Null(PollLeaderUntil(mm, 1, 19));
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(1100, 22).Code);
    }
}
