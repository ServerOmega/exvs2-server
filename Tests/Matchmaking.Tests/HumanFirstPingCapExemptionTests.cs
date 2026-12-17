using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// The measured ping cap keeps PR #31's exemptions while MinimizeHumanWait is on:
// player-created rooms skip it at once, and normal searches skip it in the wait fallback after 30 s.
// Before 30 s the fast human-first pass still applies the cap.
public class HumanFirstPingCapExemptionTests
{
    private uint _node = 9700;
    private const uint Mix = 23, Custom = 6;

    private Request.EntryMatching Solo(uint world, uint am, long room = 0)
    {
        var c = new Client { NodeId = ++_node, PcbSerial = $"P{_node}", LocId = $"L{_node}", PrefCode = 13 };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = c, MatchingTimeout = 6000,
            Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world },
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = room });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        return e;
    }

    private (List<Request.EntryMatching> Es, Matchmaker Mm) Queue(uint world, long room, bool humanFirst)
    {
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e7, NoCpuPartner = true, CrossWorldTeamRooms = false, PingTiebreak = false,
            QualityFallback = true, MinimizeHumanWait = humanFirst, PingAwarePeerTtlSeconds = 1e7,
        };
        mm.NotePeerRtt(100, 101, 280, 0);   // measured 280 ms > 260 ms cap
        var es = Enumerable.Range(0, 4).Select(i => Solo(world, (uint)(100 + i), room)).ToList();
        foreach (var e in es) Assert.Equal(ErrorCode.Success, mm.Entry(e, 0));
        return (es, mm);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Custom_room_with_a_280ms_pair_forms_at_once(bool humanFirst)
    {
        var (es, mm) = Queue(Custom, 42, humanFirst);
        var room = mm.Check(es[0].Myclient.NodeId, 1).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Normal_search_with_a_280ms_pair_waits_until_30s_then_forms(bool humanFirst)
    {
        var (es, mm) = Queue(Mix, 0, humanFirst);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 1).Room);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 29).Room);
        var room = mm.Check(es[0].Myclient.NodeId, 31).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
    }
}
