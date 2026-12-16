using System.Text.Json;
using System.Text.Json.Nodes;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-12-16] Training presence and quit-during-loading labels for Client 0.1.0-pre.17.</summary>
public class LoadExitAndTrainingTests
{
    private const uint OneOnOne = 20;

    private static PlayerConn Wired() => new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20, Region = "NA" };

    private static (FedWorld W, Dictionary<uint, SeatProfile> P, FedServer La, FedServer Fr) World()
    {
        var w = new FedWorld();
        var profiles = new Dictionary<uint, SeatProfile>();
        Action<Matchmaker> tweak = mm => mm.ProfileOf = (am, _) => profiles.TryGetValue(am, out var p) ? p : null;
        var la = w.Add("LA", 101, mmTweak: tweak);
        var fr = w.Add("France", 202, mmTweak: tweak);
        w.Start();
        w.Latency(la, fr, 10);
        return (w, profiles, la, fr);
    }

    private static (FedWorld W, FedServer La, uint A, uint B, uint RoomId) LocalPair(FedWorld? w0 = null, FedServer? la0 = null)
    {
        FedWorld w; FedServer la;
        if (w0 is null) { (w, _, la, _) = World(); } else { w = w0; la = la0!; }
        var a = w.Enter(la, OneOnOne, Wired(), waited: 1);
        var b = w.Enter(la, OneOnOne, Wired(), waited: 0);
        var room = w.Room(la, a.Node)!;
        Assert.NotNull(w.Room(la, b.Node));
        return (w, la, a.Am, b.Am, room.RoomId);
    }

    // ---------------------------------------------------------------- training

    [Fact]
    public void Training_IsKeptAsAnActivityWord_AndShownOnTheIdleRow()
    {
        Assert.Equal("training", PresenceActivity.Clean("training"));
        Assert.Equal("training", PresenceActivity.Clean(" Training "));
        Assert.Null(PresenceActivity.Clean("hacking"));
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "A", Activity = "training", ActivityAgeSeconds = 5 }, 10);
        store.Upsert(new PresenceReport { PilotId = 1000002, Name = "B", Activity = "practice" }, 10);
        var list = store.Build(new Matchmaker.StatusCounts(2, 0, 0, 0), Array.Empty<LiveCabinet>(), 2, 90, 200, "t", 10, DateTime.UtcNow);
        Assert.Equal("training", list.Players.Single(p => p.Name == "A").Activity);
        Assert.Equal("practice", list.Players.Single(p => p.Name == "B").Activity);
        Assert.Contains("\"activity\":\"training\"", JsonSerializer.Serialize(list.Players.Single(p => p.Name == "A")));
    }

    // ---------------------------------------------------------------- load exit

    [Fact]
    public void LoadExit_IsShownOnThatSeat_ToTheOtherPlayer()
    {
        var (w, la, a, b, roomId) = LocalPair();
        var pkA = Matchmaker.SeatPilotKey(roomId, a);
        var pkB = Matchmaker.SeatPilotKey(roomId, b);
        var before = JsonSerializer.Serialize(la.Mm.CurrentRoomOf(b, w.Now()));
        Assert.DoesNotContain("loadExit", before);   // nothing reported: no new fields, same as before for every Client

        Assert.True(la.Mm.NoteRoomLoadExit(roomId, pkA, "quit", w.Now()));
        var vb = la.Mm.CurrentRoomOf(b, w.Now())!;
        Assert.Equal("quit", Assert.Single(vb.Seats, s => s.PilotKey == pkA).LoadExit);
        Assert.Null(Assert.Single(vb.Seats, s => s.PilotKey == pkB).LoadExit);
        Assert.Null(Assert.Single(vb.Seats, s => s.PilotKey == pkA).LoadExitCount);   // one report is not a repeat
        var json = JsonSerializer.Serialize(vb);
        Assert.Contains("\"loadExit\":\"quit\"", json);
        Assert.DoesNotContain("loadExitCount", json);
    }

    [Theory]
    [InlineData("killed")]
    [InlineData("closed")]
    [InlineData("QUIT")]
    public void LoadExit_KindsAreKept(string kind)
    {
        var (w, la, a, b, roomId) = LocalPair();
        var pkA = Matchmaker.SeatPilotKey(roomId, a);
        Assert.True(la.Mm.NoteRoomLoadExit(roomId, pkA, kind, w.Now()));
        Assert.Equal(kind.ToLowerInvariant(), Assert.Single(la.Mm.CurrentRoomOf(b, w.Now())!.Seats, s => s.PilotKey == pkA).LoadExit);
    }

    [Fact]
    public void LoadExit_RefusesUnknownRoomsSeatsAndKinds()
    {
        var (w, la, a, b, roomId) = LocalPair();
        var pkA = Matchmaker.SeatPilotKey(roomId, a);
        Assert.False(la.Mm.NoteRoomLoadExit(roomId, "0123456789abcdef", "quit", w.Now()));   // not a seat
        Assert.False(la.Mm.NoteRoomLoadExit(roomId + 1, pkA, "quit", w.Now()));              // not that room
        Assert.False(la.Mm.NoteRoomLoadExit(roomId, pkA, "crashed", w.Now()));               // unknown kind
        Assert.False(la.Mm.NoteRoomLoadExit(roomId, null, "quit", w.Now()));
        Assert.All(la.Mm.CurrentRoomOf(b, w.Now())!.Seats, s => Assert.Null(s.LoadExit));
    }

    private static uint _node = 90_000;

    /// <summary>Two known cards search again and get a new room (both fetch it).</summary>
    private static uint Rematch(FedWorld w, FedServer la, uint amA, uint amB)
    {
        var nodes = new List<uint>();
        foreach (var am in new[] { amA, amB })
        {
            var e = new nue.protocol.mms.Request.EntryMatching
            {
                ApplyId = 1, Myclient = FedWorld.Cl(++_node), MatchingTimeout = 600, Myplayer = new nue.protocol.mms.Player { BanapassportAmId = am },
                World = new nue.protocol.mms.World { MuchaGameId = "GIB1", Version = 1, WorldId = OneOnOne },
            };
            e.Myplayer.Parameters.Add(new nue.protocol.mms.Player.Parameter { AttributeId = 1, parameter = 0 });
            e.Myplayer.Parameters.Add(new nue.protocol.mms.Player.Parameter { AttributeId = 2, parameter = 0 });
            e.Myplayer.Parameters.Add(new nue.protocol.mms.Player.Parameter { AttributeId = 4, parameter = 0 });
            la.Conns[am] = Wired();
            Assert.Equal(nue.protocol.mms.ErrorCode.Success, la.Mm.Entry(e, w.Now() - 1));
            nodes.Add(e.Myclient.NodeId);
        }
        var room = nodes.Select(n => w.Room(la, n)).FirstOrDefault(r => r is not null);
        Assert.NotNull(room);
        return room!.RoomId;
    }

    [Fact]
    public void LoadExit_RepeatCountsQuitAndKilled_OncePerRoom_NotClosed()
    {
        var (w, la, a, b, room0) = LocalPair();
        var kinds = new[] { "quit", "closed", "killed", "quit" };
        var wants = new int?[] { null, null, 2, 3 };
        for (var i = 0; i < kinds.Length; i++)
        {
            var roomId = i == 0 ? room0 : Rematch(w, la, a, b);
            var pkA = Matchmaker.SeatPilotKey(roomId, a);
            Assert.True(la.Mm.NoteRoomLoadExit(roomId, pkA, kinds[i], w.Now() + i));
            Assert.True(la.Mm.NoteRoomLoadExit(roomId, pkA, "quit", w.Now() + i));   // a repeat for the same room changes nothing
            var seat = Assert.Single(la.Mm.CurrentRoomOf(b, w.Now() + i)!.Seats, s => s.PilotKey == pkA);
            Assert.Equal(kinds[i], seat.LoadExit);
            Assert.Equal(wants[i], seat.LoadExitCount);
        }
        // the count is kept for 6 hours
        Assert.Equal(3, la.Mm.CurrentRoomOf(b, w.Now() + 3)!.Seats.Single(s => !s.Cpu && s.PilotKey == Matchmaker.SeatPilotKey(la.Mm.CurrentRoomOf(b, w.Now() + 3)!.RoomId, a)).LoadExitCount);
    }

    [Fact]
    public void LoadExit_LabelExpiresAfterTheRoomTtl()
    {
        var (w, la, a, b, roomId) = LocalPair();
        var pkA = Matchmaker.SeatPilotKey(roomId, a);
        Assert.True(la.Mm.NoteRoomLoadExit(roomId, pkA, "quit", w.Now()));
        la.Mm.LoadExitRoomTtl = 60;
        Assert.Equal("quit", Assert.Single(la.Mm.CurrentRoomOf(b, w.Now() + 30)!.Seats, s => s.PilotKey == pkA).LoadExit);
        Assert.Null(Assert.Single(la.Mm.CurrentRoomOf(b, w.Now() + 61)!.Seats, s => s.PilotKey == pkA).LoadExit);
    }

    [Fact]
    public async Task LoadExit_ReachesTheOtherServerOfACrossServerRoom()
    {
        var (w, _, la, fr) = World();
        await w.Pump(1);
        var a = w.Enter(la, OneOnOne, Wired(), waited: 20);
        var b = w.Enter(fr, OneOnOne, Wired(), waited: 20);
        await w.Pump(4);
        var room = w.Room(la, a.Node) ?? w.Room(fr, b.Node);
        Assert.NotNull(room);
        w.Room(la, a.Node); w.Room(fr, b.Node);
        await w.Pump(4);
        var roomId = room!.RoomId;
        var laView = la.Mm.CurrentRoomOf(a.Am, w.Now());
        var home = laView is not null && laView.Seats.Any(s => s.PilotKey == Matchmaker.SeatPilotKey(roomId, a.Am)) ? la : fr;
        var other = home == la ? fr : la;
        var reporter = home == la ? a.Am : b.Am;
        var viewer = home == la ? b.Am : a.Am;
        var pk = Matchmaker.SeatPilotKey(roomId, reporter);
        Assert.NotNull(home.Mm.CurrentRoomOf(reporter, w.Now()));
        Assert.True(home.Mm.NoteRoomLoadExit(roomId, pk, "killed", w.Now()));
        await w.Pump(4);
        var v = other.Mm.CurrentRoomOf(viewer, w.Now());
        Assert.NotNull(v);
        Assert.Equal("killed", Assert.Single(v!.Seats, s => s.PilotKey == pk).LoadExit);
    }

    [Fact]
    public void LoadExit_PeerEntryForAnUnknownSeatIsIgnored()
    {
        var (w, la, a, b, roomId) = LocalPair();
        var entries = new List<JsonObject> { new() { ["sk"] = "0123456789abcdef", ["kind"] = "loadexit", ["pk"] = "0123456789abcdef", ["exit"] = "quit" } };
        la.Mm.ApplyPeerRoomData("France", 202, roomId, Array.Empty<string>(), Array.Empty<JsonObject>(), entries, w.Now());
        Assert.All(la.Mm.CurrentRoomOf(b, w.Now())!.Seats, s => Assert.Null(s.LoadExit));
    }
}
