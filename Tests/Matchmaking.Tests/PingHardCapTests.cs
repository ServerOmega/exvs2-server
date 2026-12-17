using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-13 ping limit] ConnectionFilter.PingHardCapMs: two players whose MEASURED cab-to-cab ping is over the cap never share a
// room (the game would refuse to start it); the cap never relaxes; unknown pairs still match; 0 = off; Mix stays 4 humans.
public class PingHardCapTests
{
    private uint _node = 9100;
    private const uint Mix = 23, OneOnOne = 20;

    private static Client Cl(uint node)
    {
        var c = new Client { NodeId = node, PcbSerial = $"P{node}", LocId = $"L{node}", PrefCode = 13 };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private Request.EntryMatching Solo(uint world, uint am)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(++_node), MatchingTimeout = 6000,
            Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        return e;
    }

    private static Matchmaker New(Action<Matchmaker>? tweak = null)
    {
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e7, NoCpuPartner = true, CrossWorldTeamRooms = false, PingTiebreak = false, QualityFallback = false,
        };
        tweak?.Invoke(mm);
        return mm;
    }

    private (List<Request.EntryMatching> Es, Matchmaker Mm) Queue(uint world, int n, Action<Matchmaker>? tweak = null)
    {
        var mm = New(tweak);
        var es = new List<Request.EntryMatching>();
        for (var i = 0; i < n; i++)
        {
            var e = Solo(world, (uint)(100 + i));
            Assert.Equal(ErrorCode.Success, mm.Entry(e, 0));
            es.Add(e);
        }
        return (es, mm);
    }

    private static HashSet<uint> Nodes(Matchmaker.Room r) => r.Clients.Select(c => c.Client.NodeId).ToHashSet();
    private static HashSet<uint> Pick(List<Request.EntryMatching> es, params int[] i) => i.Select(x => es[x].Myclient.NodeId).ToHashSet();

    [Fact]
    public void Default_is_260_ms()
    {
        Assert.Equal(260, New().PingHardCapMs);
    }

    [Fact]
    public void Measured_pair_over_the_cap_is_kept_apart_and_another_legal_room_forms()
    {
        // ping-aware pairing is OFF: the hard cap works on its own
        var (es, mm) = Queue(Mix, 5, m => m.NotePeerRtt(100, 101, 280, 0));
        var room = mm.Check(es[0].Myclient.NodeId, 1).Room;
        Assert.NotNull(room);
        Assert.Equal(Pick(es, 0, 2, 3, 4), Nodes(room!));
        Assert.True(mm.PingHardCapDefers > 0);
    }

    [Fact]
    public void The_cap_never_relaxes_with_wait_and_mix_never_falls_back()
    {
        var (es, mm) = Queue(Mix, 4, m => { m.PingAwarePeerTtlSeconds = 1e7; m.NotePeerRtt(100, 101, 280, 0); });
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 1).Room);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 120).Room);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 3000).Room);   // still no room: the game would refuse it; no 1v1 / CPU fallback
        foreach (var e in es) Assert.Null(mm.Check(e.Myclient.NodeId, 3000).Room);
    }

    [Fact]
    public void Unknown_pairs_and_pairs_under_the_cap_match_at_once()
    {
        var (es, mm) = Queue(Mix, 4);
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 1).Room);
        var (es2, mm2) = Queue(Mix, 4, m => m.NotePeerRtt(100, 101, 250, 0));
        Assert.NotNull(mm2.Check(es2[0].Myclient.NodeId, 1).Room);
        Assert.Equal(0, mm2.PingHardCapDefers);
    }

    [Fact]
    public void Zero_turns_the_cap_off()
    {
        var (es, mm) = Queue(Mix, 4, m => { m.PingHardCapMs = 0; m.NotePeerRtt(100, 101, 400, 0); });
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 1).Room);
    }

    [Fact]
    public void An_old_sample_expires_with_the_peer_ttl()
    {
        var (es, mm) = Queue(Mix, 4, m => { m.PingAwarePeerTtlSeconds = 600; m.NotePeerRtt(100, 101, 280, 0); });
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 1).Room);
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 700).Room);
    }

    [Fact]
    public void A_pre_battle_report_feeds_the_cap()
    {
        var mm = New();
        var a = Solo(OneOnOne, 70001); var b = Solo(OneOnOne, 70002);
        Assert.Equal(ErrorCode.Success, mm.Entry(a, 0));
        Assert.Equal(ErrorCode.Success, mm.Entry(b, 0));
        var room = mm.Check(a.Myclient.NodeId, 1).Room;
        Assert.NotNull(room);
        var view = mm.CurrentRoomOf(70001, 1)!;
        var pkA = Matchmaker.SeatPilotKey(view.RoomId, 70001);
        var skB = view.Seats.Single(s => s.PilotKey != pkA && s.SerialKey is not null).SerialKey!;

        Assert.Equal(0, mm.NoteRoomPreBattle(view.RoomId, "0123456789abcdef", new[] { (skB, 280) }, 2));   // not a seat of the room
        Assert.Equal(1, mm.NoteRoomPreBattle(view.RoomId, pkA, new[] { (skB, 280) }, 2));

        // both search again (the game redid the entry): the same two are not put together again
        var a2 = Solo(OneOnOne, 70001); var b2 = Solo(OneOnOne, 70002);
        mm.Entry(a2, 40); mm.Entry(b2, 40);
        Assert.Null(mm.Check(a2.Myclient.NodeId, 41).Room);
        Assert.Null(mm.Check(b2.Myclient.NodeId, 300).Room);
    }
}
