using System.Text.Json;
using nue.protocol.mms;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-11-22 batch] Cross-server team partners (profile from the card's own server, room shown at home) and
/// drops (marked in the room view, shared with the other servers of the room).</summary>
public class PartnerDropTests
{
    private const uint OneOnOne = 20, Mix = 23;

    private static PlayerConn Wired(int bars = 5, string? region = null) => new(LinkKind.Wired, ConnPref.Anyone) { Bars = bars, RttMs = 20, Region = region };
    private static SeatProfile Pub(string name) => new(name, false, 1101, 3, 4, "unknown");

    private static (FedWorld W, Dictionary<uint, SeatProfile> LaP, Dictionary<uint, SeatProfile> TpP, FedServer La, FedServer Tp) World()
    {
        var w = new FedWorld();
        var laP = new Dictionary<uint, SeatProfile>();
        var tpP = new Dictionary<uint, SeatProfile>();
        // each server only has presence for its own cards (a card reports to its own server)
        var la = w.Add("LA", 101, mmTweak: mm => mm.ProfileOf = (am, _) => laP.TryGetValue(am, out var p) ? p : null);
        var tp = w.Add("TP", 303, mmTweak: mm => mm.ProfileOf = (am, _) => tpP.TryGetValue(am, out var p) ? p : null);
        w.Start();
        w.Latency(la, tp, 10);
        return (w, laP, tpP, la, tp);
    }

    private static uint _node = 70_000;

    /// <summary>A team searching on <paramref name="s"/>: its leader is a card of s, the partner a card of <paramref name="partnerHome"/>.</summary>
    private static (uint LeaderNode, uint LeaderAm, uint PartnerNode, uint PartnerAm) CrossTeam(FedWorld w, FedServer s, FedServer partnerHome, uint world)
    {
        var am = w.Am(s);
        var pam = w.Am(partnerHome);
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = FedWorld.Cl(++_node), MatchingTimeout = 600, Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world },
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        var pc = FedWorld.Cl(++_node);
        e.Groups.Add(new Request.EntryMatching.Group { Client = pc, Player = new Player { BanapassportAmId = pam } });
        s.Conns[am] = Wired();
        Assert.Equal(ErrorCode.Success, s.Mm.Entry(e, w.Now() - 20));
        return (e.Myclient.NodeId, am, pc.NodeId, pam);
    }

    [Fact]
    public async Task TeamPartnerFromAnotherServer_GetsItsNameAndConnection_AndItsHomeShowsTheRoom()
    {
        var (w, laP, tpP, la, tp) = World();
        await w.Pump(1);   // descriptors: each knows the other's wire block
        var team = CrossTeam(w, tp, la, Mix);
        tpP[team.LeaderAm] = Pub("TP leader");
        laP[team.PartnerAm] = Pub("LA partner");
        la.Conns[team.PartnerAm] = Wired(4, "NA");
        var s1 = w.Enter(tp, Mix, Wired(), waited: 20); tpP[s1.Am] = Pub("TP solo 1");
        var s2 = w.Enter(tp, Mix, Wired(), waited: 20); tpP[s2.Am] = Pub("TP solo 2");
        var room = w.Room(tp, team.LeaderNode);
        Assert.NotNull(room);
        var pk = Matchmaker.SeatPilotKey(room!.RoomId, team.PartnerAm);

        // before the partner's server answered: a bare seat (what the 11:30 test showed as "Player")
        Assert.Null(Assert.Single(tp.Mm.CurrentRoomOf(team.LeaderAm, w.Now())!.Seats, s => s.PilotKey == pk).Name);
        Assert.Null(la.Mm.CurrentRoomOf(team.PartnerAm, w.Now()));

        await w.Pump(2);
        var seat = Assert.Single(tp.Mm.CurrentRoomOf(team.LeaderAm, w.Now())!.Seats, s => s.PilotKey == pk);
        Assert.Equal("LA partner", seat.Name);
        Assert.Equal(4, seat.Bars);
        Assert.Equal("wired", seat.Connection);
        Assert.Equal("NA", seat.Region);
        Assert.Equal(3u, seat.ClassId);

        // the partner's own server now says it is in that room, with every seat named
        var home = la.Mm.CurrentRoomOf(team.PartnerAm, w.Now());
        Assert.NotNull(home);
        Assert.Equal(room.RoomId, home!.RoomId);
        Assert.True(home.CrossServer);
        Assert.Equal("TP", home.HostServer);
        Assert.Equal(4, home.Seats.Count);
        var me = Assert.Single(home.Seats, s => s.You);
        Assert.Equal(pk, me.PilotKey);
        Assert.Equal("LA partner", me.Name);
        Assert.Equal("self", me.Home);
        Assert.Contains(home.Seats, s => s.Name == "TP leader" && s.Home == "peer" && s.Server == "TP");
        Assert.Contains(home.Seats, s => s.Name == "TP solo 2");
        // no ids in either view
        var json = JsonSerializer.Serialize(home);
        Assert.DoesNotContain(team.PartnerAm.ToString(), json);
        Assert.DoesNotContain(team.LeaderAm.ToString(), json);

        // the pair searches again on TP: the room is over at home too
        var again = new Request.EntryMatching
        {
            ApplyId = 2, Myclient = FedWorld.Cl(team.LeaderNode), MatchingTimeout = 600, Myplayer = new Player { BanapassportAmId = team.LeaderAm },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = Mix },
        };
        again.Groups.Add(new Request.EntryMatching.Group { Client = FedWorld.Cl(team.PartnerNode), Player = new Player { BanapassportAmId = team.PartnerAm } });
        w.Offset += 200;
        Assert.Equal(ErrorCode.Success, tp.Mm.Entry(again, w.Now()));
        await w.Pump(2);
        Assert.Null(la.Mm.CurrentRoomOf(team.PartnerAm, w.Now()));
    }

    [Fact]
    public void A_server_only_speaks_for_its_own_cards()
    {
        var (w, laP, _, la, tp) = World();
        var tpCard = w.Am(tp);
        var room = new PartnerRoom(5, Mix, "mix-match", 1, true, null, new[] { new PartnerSeat(0, false, null, "0123456789abcdef", null, null, PlayerConn.Default, false, null, null) });
        Assert.False(la.Mm.NotePartnerRoom(tp.Key.ServerId, tpCard, room, w.Now()));   // not LA's card
        laP[w.Am(la)] = Pub("x");
        Assert.Null(la.Mm.OwnCardForPeer(tpCard, w.Now()));
        la.Mm.NotePartnerProfile(303, w.Am(la), Pub("spoof"), Wired(), w.Now());          // TP can't describe an LA card
    }

    [Fact]
    public void Wire_format_round_trips_and_drops_junk()
    {
        var r = new PartnerRoom(7, Mix, "mix-match", 12.5, true, "srv1-abc", new[]
        {
            new PartnerSeat(0, false, "srv1-abc", "0123456789abcdef", "fedcba9876543210", Pub("A"), Wired(4), true, 33, 40),
            new PartnerSeat(1, true, null, null, null, null, PlayerConn.Default, false, null, null),
        }, "drop", 3);
        var back = FederationNode.PartnerRoomFrom(FederationNode.PartnerRoomTo(r))!;
        Assert.Equal(7u, back.RoomId);
        Assert.Equal("drop", back.Ended);
        Assert.True(back.Seats[0].Dropped);
        Assert.Equal("A", back.Seats[0].Pub!.Name);
        Assert.Equal(33, back.Seats[0].GamePingMs);
        Assert.True(back.Seats[1].Cpu);
        var bad = FederationNode.PartnerRoomTo(r);
        bad["mode"] = "<script>";
        ((System.Text.Json.Nodes.JsonObject)((System.Text.Json.Nodes.JsonArray)bad["seats"]!)[0]!)["pk"] = "not-a-key";
        var b2 = FederationNode.PartnerRoomFrom(bad)!;
        Assert.Equal("", b2.Mode);
        Assert.Null(b2.Seats[0].PilotKey);
        Assert.Null(FederationNode.PartnerRoomFrom(null));
    }

    // ---------------- drops ----------------

    private static (FedWorld W, FedServer La, (uint Node, uint Am) A, (uint Node, uint Am) B, uint RoomId) LocalPair()
    {
        var (w, laP, _, la, _) = World();
        var a = w.Enter(la, OneOnOne, Wired(), waited: 1); laP[a.Am] = Pub("A");
        var b = w.Enter(la, OneOnOne, Wired(), waited: 0); laP[b.Am] = Pub("B");
        var room = w.Room(la, a.Node)!;
        Assert.NotNull(w.Room(la, b.Node));   // both fetched
        return (w, la, (a.Node, a.Am), (b.Node, b.Am), room.RoomId);
    }

    [Fact]
    public void Client_report_of_a_failed_battle_ends_the_room_and_marks_who_dropped()
    {
        var (w, la, a, b, roomId) = LocalPair();
        Assert.Null(la.Mm.CurrentRoomOf(a.Am, w.Now())!.Ended);
        var pkA = Matchmaker.SeatPilotKey(roomId, a.Am);
        var pkB = Matchmaker.SeatPilotKey(roomId, b.Am);
        Assert.False(la.Mm.NoteRoomDrop(roomId, new[] { pkB }, "0123456789abcdef", w.Now()));   // the reporter must be in the room
        Assert.False(la.Mm.NoteRoomDrop(roomId + 1, new[] { pkB }, pkA, w.Now()));
        Assert.Null(la.Mm.CurrentRoomOf(a.Am, w.Now())!.Ended);
        Assert.True(la.Mm.NoteRoomDrop(roomId, new[] { pkB }, pkA, w.Now()));
        var v = la.Mm.CurrentRoomOf(a.Am, w.Now())!;
        Assert.Equal("drop", v.Ended);
        Assert.True(Assert.Single(v.Seats, s => s.PilotKey == pkB).Dropped);
        Assert.True(Assert.Single(v.Seats, s => s.PilotKey == pkB).FirstDrop);
        Assert.False(Assert.Single(v.Seats, s => s.PilotKey == pkA).Dropped);
        Assert.False(Assert.Single(v.Seats, s => s.PilotKey == pkA).FirstDrop);
        var json = JsonSerializer.Serialize(v);
        Assert.Contains("\"dropped\":true", json);
        Assert.Contains("\"firstDrop\":true", json);
        Assert.Contains(la.Log, l => l.Contains("ROOM-DROP"));
    }

    [Fact]
    public void Cancel_after_the_room_was_fetched_is_a_drop_of_that_seat()
    {
        var (w, la, a, b, roomId) = LocalPair();
        la.Mm.Cancel(b.Node, w.Now());
        var v = la.Mm.CurrentRoomOf(a.Am, w.Now())!;
        Assert.Equal("drop", v.Ended);
        var dropped = Assert.Single(v.Seats, s => s.PilotKey == Matchmaker.SeatPilotKey(roomId, b.Am));
        Assert.True(dropped.Dropped);
        Assert.True(dropped.FirstDrop);
    }

    [Fact]
    public void Normal_end_winners_continue_and_losers_card_out_is_not_a_drop()
    {
        var (w, la, a, b, roomId) = LocalPair();
        // the match runs; ~30 s after it the winner searches again (continue), the loser's card goes out and back in ~60 s
        w.Offset += 150;
        var again = new Request.EntryMatching
        {
            ApplyId = 2, Myclient = FedWorld.Cl(a.Node), MatchingTimeout = 600, Myplayer = new Player { BanapassportAmId = a.Am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = OneOnOne },
        };
        Assert.Equal(ErrorCode.Success, la.Mm.Entry(again, w.Now()));
        w.Offset += 30;
        var vb = la.Mm.CurrentRoomOf(b.Am, w.Now());
        Assert.NotNull(vb);
        Assert.Null(vb!.Ended);
        Assert.DoesNotContain(vb.Seats, s => s.Dropped);
        // the continuing winner cancels its NEW search: not a drop of the old room either
        la.Mm.Cancel(a.Node, w.Now(), applyId: 2);
        Assert.Null(la.Mm.CurrentRoomOf(b.Am, w.Now())!.Ended);
        Assert.DoesNotContain(la.Log, l => l.Contains("ROOM-DROP"));
    }

    [Fact]
    public void Cancel_before_anyone_fetched_dissolves_the_room_without_a_drop()
    {
        var (w, laP, _, la, _) = World();
        var a = w.Enter(la, OneOnOne, Wired(), waited: 1); laP[a.Am] = Pub("A");
        var b = w.Enter(la, OneOnOne, Wired(), waited: 0); laP[b.Am] = Pub("B");
        la.Mm.Cancel(b.Node, w.Now());
        Assert.DoesNotContain(la.Log, l => l.Contains("ROOM-DROP"));
    }

    [Fact]
    public async Task A_drop_in_a_cross_server_room_reaches_the_other_server()
    {
        var (w, laP, tpP, la, tp) = World();
        var a = w.Enter(la, OneOnOne, Wired()); laP[a.Am] = Pub("A");
        var b = w.Enter(tp, OneOnOne, Wired()); tpP[b.Am] = Pub("B");
        await w.Pump(4);
        var ra = w.Room(la, a.Node); var rb = w.Room(tp, b.Node);
        Assert.NotNull(ra); Assert.NotNull(rb);
        Assert.Equal(ra!.RoomId, rb!.RoomId);
        var pkA = Matchmaker.SeatPilotKey(ra.RoomId, a.Am);
        var pkB = Matchmaker.SeatPilotKey(ra.RoomId, b.Am);
        // B's Client reports the failed battle on TP: A dropped
        Assert.True(tp.Mm.NoteRoomDrop(ra.RoomId, new[] { pkA }, pkB, w.Now()));
        await w.Pump(2);
        var v = la.Mm.CurrentRoomOf(a.Am, w.Now())!;
        Assert.Equal("drop", v.Ended);
        Assert.True(Assert.Single(v.Seats, s => s.You).Dropped);
        Assert.True(Assert.Single(v.Seats, s => s.You).FirstDrop);
        Assert.False(Assert.Single(v.Seats, s => !s.You).Dropped);
        Assert.False(Assert.Single(v.Seats, s => !s.You).FirstDrop);
    }

    [Fact]
    public async Task A_drop_in_a_partner_room_shows_at_the_partners_home()
    {
        var (w, laP, tpP, la, tp) = World();
        await w.Pump(1);
        var team = CrossTeam(w, tp, la, Mix);
        tpP[team.LeaderAm] = Pub("TP leader"); laP[team.PartnerAm] = Pub("LA partner");
        var s1 = w.Enter(tp, Mix, Wired(), waited: 20); tpP[s1.Am] = Pub("S1");
        var s2 = w.Enter(tp, Mix, Wired(), waited: 20); tpP[s2.Am] = Pub("S2");
        var room = w.Room(tp, team.LeaderNode)!;
        foreach (var n in new[] { s1.Node, s2.Node }) Assert.NotNull(w.Room(tp, n));
        await w.Pump(2);
        Assert.NotNull(la.Mm.CurrentRoomOf(team.PartnerAm, w.Now()));
        tp.Mm.Cancel(s2.Node, w.Now());   // a solo's load failed
        await w.Pump(3);   // next partner round carries it
        var home = la.Mm.CurrentRoomOf(team.PartnerAm, w.Now())!;
        Assert.Equal("drop", home.Ended);
        var first = Assert.Single(home.Seats, s => s.PilotKey == Matchmaker.SeatPilotKey(room.RoomId, s2.Am));
        Assert.True(first.Dropped);
        Assert.True(first.FirstDrop);
        // and the partner's Client can report one too: it goes back to the holder
        Assert.True(la.Mm.NoteRoomDrop(room.RoomId, new[] { Matchmaker.SeatPilotKey(room.RoomId, s1.Am) }, Matchmaker.SeatPilotKey(room.RoomId, team.PartnerAm), w.Now()));
        await w.Pump(2);
        var holder = tp.Mm.CurrentRoomOf(team.LeaderAm, w.Now())!;
        Assert.True(Assert.Single(holder.Seats, s => s.PilotKey == Matchmaker.SeatPilotKey(room.RoomId, s1.Am)).Dropped);
        Assert.False(Assert.Single(holder.Seats, s => s.PilotKey == Matchmaker.SeatPilotKey(room.RoomId, s1.Am)).FirstDrop);
        Assert.True(Assert.Single(holder.Seats, s => s.PilotKey == Matchmaker.SeatPilotKey(room.RoomId, s2.Am)).FirstDrop);
    }

    [Fact]
    public void First_drop_is_the_seat_named_in_the_earliest_report_and_stays()
    {
        var (w, la, a, b, roomId) = LocalPair();
        var pkA = Matchmaker.SeatPilotKey(roomId, a.Am);
        var pkB = Matchmaker.SeatPilotKey(roomId, b.Am);
        Assert.True(la.Mm.NoteRoomDrop(roomId, new[] { pkB }, pkA, w.Now()));
        Assert.True(la.Mm.NoteRoomDrop(roomId, new[] { pkA, pkB }, pkB, w.Now() + 1));
        var v = la.Mm.CurrentRoomOf(a.Am, w.Now())!;
        Assert.True(Assert.Single(v.Seats, s => s.PilotKey == pkA).Dropped);
        Assert.False(Assert.Single(v.Seats, s => s.PilotKey == pkA).FirstDrop);
        Assert.True(Assert.Single(v.Seats, s => s.PilotKey == pkB).FirstDrop);
        Assert.DoesNotContain("\"firstDrop\":false", JsonSerializer.Serialize(v));
    }

    [Fact]
    public void A_first_report_that_names_two_seats_does_not_pick_a_first_drop()
    {
        var (w, la, a, b, roomId) = LocalPair();
        var pkA = Matchmaker.SeatPilotKey(roomId, a.Am);
        var pkB = Matchmaker.SeatPilotKey(roomId, b.Am);
        Assert.True(la.Mm.NoteRoomDrop(roomId, new[] { pkA, pkB }, pkA, w.Now()));
        var v = la.Mm.CurrentRoomOf(a.Am, w.Now())!;
        Assert.All(v.Seats.Where(s => !s.Cpu), s => Assert.True(s.Dropped));
        Assert.DoesNotContain(v.Seats, s => s.FirstDrop);
        Assert.DoesNotContain("firstDrop", JsonSerializer.Serialize(v));
    }

    [Fact]
    public void An_empty_then_a_named_report_makes_that_seat_first()
    {
        var (w, la, a, b, roomId) = LocalPair();
        var pkA = Matchmaker.SeatPilotKey(roomId, a.Am);
        var pkB = Matchmaker.SeatPilotKey(roomId, b.Am);
        Assert.True(la.Mm.NoteRoomDrop(roomId, Array.Empty<string>(), pkA, w.Now()));
        Assert.Equal("drop", la.Mm.CurrentRoomOf(a.Am, w.Now())!.Ended);
        Assert.DoesNotContain(la.Mm.CurrentRoomOf(a.Am, w.Now())!.Seats, s => s.FirstDrop);
        Assert.True(la.Mm.NoteRoomDrop(roomId, new[] { pkB }, pkA, w.Now() + 1));
        Assert.True(Assert.Single(la.Mm.CurrentRoomOf(a.Am, w.Now())!.Seats, s => s.PilotKey == pkB).FirstDrop);
    }
}
