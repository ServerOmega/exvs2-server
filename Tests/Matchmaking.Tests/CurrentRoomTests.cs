using System.Text.Json;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-11-20 current room] GET /tag/room/{pilotId}: who is in my room, local and across servers.</summary>
public class CurrentRoomTests
{
    private const uint OneOnOne = 20, Mix = 23;

    private static PlayerConn Wired(int bars = 5, string? region = null) => new(LinkKind.Wired, ConnPref.Anyone) { Bars = bars, RttMs = 20, Region = region };
    private static PlayerConn Wifi(int bars = 3, string? region = null) => new(LinkKind.Wifi, ConnPref.Anyone) { Bars = bars, RttMs = 60, Region = region };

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

    private static SeatProfile Pub(string name, uint ms = 0, bool hidden = false) => new(name, hidden, ms, 3, 4, "stable");

    [Fact]
    public void SeatKeys_MatchTheClientsHash()
    {
        // exvs2-card-server Core/Play/MatchNet.cs SeatKeys must give the same (it matches post-match rows to seats)
        Assert.Equal("3eb99ba28e7628c8", Matchmaker.SeatPilotKey(42, 7));
        Assert.Equal("412520cc76725737", Matchmaker.SeatSerialKey(42, "ABC123"));
    }

    [Fact]
    public void LocalRoom_BothPlayersSeeTheRoom_AndSearchingAgainEndsIt()
    {
        var (w, p, la, _) = World();
        var a = w.Enter(la, OneOnOne, Wired(5, "NA"), waited: 1);
        p[a.Am] = Pub("Amuro", ms: 1101);
        var b = w.Enter(la, OneOnOne, Wifi(3, "JP"), waited: 0);
        p[b.Am] = Pub("Char", ms: 2202);
        var room = w.Room(la, a.Node);
        Assert.NotNull(room);

        var va = la.Mm.CurrentRoomOf(a.Am, w.Now());
        Assert.NotNull(va);
        Assert.Equal(room!.RoomId, va!.RoomId);
        Assert.False(va.CrossServer);
        Assert.Equal(2, va.Seats.Count);
        Assert.Equal(new uint[] { 0, 1 }, va.Seats.Select(s => s.Side).OrderBy(x => x));
        var me = Assert.Single(va.Seats, s => s.You);
        Assert.Equal("Amuro", me.Name);
        Assert.Equal(1101u, me.FavMsId);
        Assert.Equal("NA", me.Region);
        Assert.Equal(5, me.Bars);
        Assert.Equal("wired", me.Connection);
        Assert.Equal("self", me.Home);
        Assert.Equal(Matchmaker.SeatPilotKey(room.RoomId, a.Am), me.PilotKey);
        Assert.Equal(Matchmaker.SeatSerialKey(room.RoomId, $"PCB{a.Node}"), me.SerialKey);
        var other = Assert.Single(va.Seats, s => !s.You);
        Assert.Equal("Char", other.Name);
        Assert.Equal("wifi", other.Connection);
        Assert.Equal(3, other.Bars);
        Assert.Equal("JP", other.Region);
        // the other player sees the same room with themselves marked
        var vb = la.Mm.CurrentRoomOf(b.Am, w.Now());
        Assert.Equal("Char", Assert.Single(vb!.Seats, s => s.You).Name);
        // live: a name change shows on the next read
        p[b.Am] = Pub("Char Aznable");
        Assert.Contains(la.Mm.CurrentRoomOf(a.Am, w.Now())!.Seats, s => s.Name == "Char Aznable");
        // a stranger's pilot id is in no room
        Assert.Null(la.Mm.CurrentRoomOf(999, w.Now()));

        // a rematch in the same room keeps it (no new search); a new search ends it for that player
        w.Offset += 300;
        Assert.NotNull(la.Mm.CurrentRoomOf(a.Am, w.Now()));
        var e = new nue.protocol.mms.Request.EntryMatching
        {
            ApplyId = 2, Myclient = FedWorld.Cl(a.Node), MatchingTimeout = 600, Myplayer = new nue.protocol.mms.Player { BanapassportAmId = a.Am },
            World = new nue.protocol.mms.World { MuchaGameId = "GIB1", Version = 1, WorldId = OneOnOne },
        };
        Assert.Equal(nue.protocol.mms.ErrorCode.Success, la.Mm.Entry(e, w.Now()));
        Assert.Null(la.Mm.CurrentRoomOf(a.Am, w.Now()));
        Assert.NotNull(la.Mm.CurrentRoomOf(b.Am, w.Now()));
    }

    [Fact]
    public void HiddenPlayer_NoNameRegionOrFlair_ButSideAndBars()
    {
        var (w, p, la, _) = World();
        var a = w.Enter(la, OneOnOne, Wired(), waited: 1);
        var b = w.Enter(la, OneOnOne, Wired(4, "EU"), waited: 0);
        p[a.Am] = Pub("Me");
        p[b.Am] = new SeatProfile(null, true, 0, 0, 0, "unknown");
        var v = la.Mm.CurrentRoomOf(a.Am, w.Now())!;
        var h = Assert.Single(v.Seats, s => !s.You);
        Assert.True(h.Hidden);
        Assert.Null(h.Name);
        Assert.Null(h.Region);
        Assert.Equal(0u, h.FavMsId);
        Assert.Equal(4, h.Bars);
    }

    [Fact]
    public void ReplyCarriesNoIdsSerialsOrAddresses()
    {
        var (w, p, la, _) = World();
        var a = w.Enter(la, OneOnOne, Wired(), waited: 1);
        var b = w.Enter(la, OneOnOne, Wired(), waited: 0);
        p[a.Am] = Pub("A"); p[b.Am] = Pub("B");
        var json = JsonSerializer.Serialize(new { inRoom = true, room = la.Mm.CurrentRoomOf(a.Am, w.Now()) });
        // [2026-12-17 friend id] seats carry their Friend ID (pilot id) on purpose; serials stay out
        Assert.Contains(a.Am.ToString(), json);
        Assert.Contains(b.Am.ToString(), json);
        Assert.DoesNotContain("PCB", json);
        Assert.DoesNotContain("203.0.113", json);
        Assert.DoesNotContain($"\"{a.Node}\"", json);
        Assert.Contains("\"pk\"", json);
        Assert.Contains("\"sk\"", json);
    }

    [Fact]
    public async Task CrossServerRoom_EveryHomeSeesAllFourPlayers_WithServerNames()
    {
        var (w, p, la, fr) = World();
        var units = new[] { w.Enter(la, Mix, Wired(5, "NA")), w.Enter(la, Mix, Wired(4, "NA")), w.Enter(fr, Mix, Wifi(3, "EU")), w.Enter(fr, Mix, Wired(2, "EU")) };
        var names = new[] { "LA one", "LA two", "FR one", "FR two" };
        for (var i = 0; i < 4; i++) p[units[i].Am] = Pub(names[i], ms: (uint)(1000 + i));
        await w.Pump(4);
        var rooms = units.Select((u, i) => w.Room(i < 2 ? la : fr, u.Node)).ToList();
        Assert.All(rooms, Assert.NotNull);
        var roomId = rooms[0]!.RoomId;

        for (var i = 0; i < 4; i++)
        {
            var srv = i < 2 ? la : fr;
            var v = srv.Mm.CurrentRoomOf(units[i].Am, w.Now());
            Assert.NotNull(v);
            Assert.True(v!.CrossServer);
            Assert.Equal(roomId, v.RoomId);
            Assert.Equal(4, v.Seats.Count);
            Assert.Equal(names[i], Assert.Single(v.Seats, s => s.You).Name);
            Assert.Equal(names.OrderBy(x => x), v.Seats.Select(s => s.Name!).OrderBy(x => x));
            foreach (var (s, j) in v.Seats.Select(s => (s, Array.IndexOf(names, s.Name))))
            {
                var mine = (j < 2) == (i < 2);
                Assert.Equal(mine ? "self" : "peer", s.Home);
                Assert.Equal(j < 2 ? "LA" : "France", s.Server);
                Assert.Equal(Matchmaker.SeatPilotKey(roomId, units[j].Am), s.PilotKey);
                Assert.Equal((uint)(1000 + j), s.FavMsId);
                Assert.Equal(j < 2 ? "NA" : "EU", s.Region);
            }
            Assert.Equal(2, v.Seats.Count(s => s.Side == 0));
            Assert.NotNull(v.HostServer);
        }
        // the France player who is on Wi-Fi with 3 bars shows that on LA's view too
        var laView = la.Mm.CurrentRoomOf(units[0].Am, w.Now())!;
        var fr1 = Assert.Single(laView.Seats, s => s.Name == "FR one");
        Assert.Equal("wifi", fr1.Connection);
        Assert.Equal(3, fr1.Bars);
        // both sides agree on who is on which team
        var frView = fr.Mm.CurrentRoomOf(units[2].Am, w.Now())!;
        Assert.Equal(laView.Seats.Select(s => (s.Name, s.Side)).OrderBy(x => x.Name), frView.Seats.Select(s => (s.Name, s.Side)).OrderBy(x => x.Name));
    }

    [Fact]
    public void CancelBeforeAnyoneFetched_NoRoom()
    {
        var (w, p, la, _) = World();
        var a = w.Enter(la, OneOnOne, Wired(), waited: 1);
        var b = w.Enter(la, OneOnOne, Wired(), waited: 0);
        Assert.NotNull(la.Mm.CurrentRoomOf(a.Am, w.Now()));
        la.Mm.Cancel(b.Node, w.Now());
        Assert.Null(la.Mm.CurrentRoomOf(a.Am, w.Now()));
        Assert.Null(la.Mm.CurrentRoomOf(b.Am, w.Now()));
        la.Mm.CurSetSeats(12345, "srv1-x", null);   // unknown room: ignored
        Assert.Equal(0, la.Mm.CurrentRoomCount);
    }

    [Fact]
    public void SeatsWireFormat_RoundTrips_AndDropsBadValues()
    {
        var seats = new[]
        {
            new SeatExport(7, "srv1-abc", Matchmaker.SeatPilotKey(1, 2), new SeatProfile("Kamille", false, 1234, 2, 3, "stable"), Wired(4, "JP")),
            new SeatExport(8, "srv1-abc", null, new SeatProfile("Secret", true, 99, 4, 1, "unstable"), Wifi()),
        };
        var back = FederationNode.SeatsFrom(FederationNode.SeatsTo(seats))!;
        Assert.Equal(2, back.Count);
        Assert.Equal("Kamille", back[0].Pub!.Name);
        Assert.Equal(1234u, back[0].Pub!.FavMsId);
        Assert.Equal(4, back[0].Conn.Bars);
        Assert.Equal("JP", back[0].Conn.Region);
        // hidden: no name or flair crosses the wire
        Assert.True(back[1].Pub!.Hidden);
        Assert.Null(back[1].Pub!.Name);
        Assert.Equal(0u, back[1].Pub!.FavMsId);
        Assert.DoesNotContain("Secret", FederationNode.SeatsTo(seats).ToJsonString());
        // junk home ids are dropped
        var junk = System.Text.Json.Nodes.JsonNode.Parse("[{\"n\":5,\"h\":\"http://evil\",\"pk\":\"zz\"},{\"n\":0}]") as System.Text.Json.Nodes.JsonArray;
        var j = FederationNode.SeatsFrom(junk)!;
        Assert.Equal("", Assert.Single(j).Home);
    }

    [Fact]
    public void RoomIsForgottenAfterMaxAge()
    {
        var (w, p, la, _) = World();
        la.Mm.CurrentRoomMaxAge = 100;
        var a = w.Enter(la, OneOnOne, Wired(), waited: 1);
        w.Enter(la, OneOnOne, Wired(), waited: 0);
        Assert.NotNull(la.Mm.CurrentRoomOf(a.Am, w.Now()));
        w.Offset += 101;
        Assert.Null(la.Mm.CurrentRoomOf(a.Am, w.Now()));
        Assert.Equal(0, la.Mm.CurrentRoomCount);
    }

    [Fact]
    public void CardOut_EndsTheRoomForThatCard()
    {
        var (w, p, la, _) = World();
        var outCards = new HashSet<uint>();
        la.Mm.CardIn = (am, _) => outCards.Contains(am) ? false : true;
        var a = w.Enter(la, OneOnOne, Wired(), waited: 1);
        w.Enter(la, OneOnOne, Wired(), waited: 0);
        Assert.NotNull(la.Mm.CurrentRoomOf(a.Am, w.Now()));
        outCards.Add(a.Am);
        Assert.Null(la.Mm.CurrentRoomOf(a.Am, w.Now()));
    }
}
