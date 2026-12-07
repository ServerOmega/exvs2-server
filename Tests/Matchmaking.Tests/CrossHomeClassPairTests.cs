using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>
/// 2026-11-25 11:30 PT: a class-team pair whose cabs live on two matchmaking homes (cab 1 on LA, cab 3 on
/// Taipei) was only visible on the leader's server. LA still had cab 1 in the previous XMATCH room, and the
/// pair could not wait in practice or meet another team. These tests cover the matchmaker side: federate the
/// team ticket, ROOM-END leftover membership on every home, hold with PairPracticeSearch / NOCPU, never mix
/// the pair with solos (CrossWorldTeamRooms stays off). The practice-party "partner lost" prompt itself is
/// game-side and is not exercised here.
/// </summary>
public class CrossHomeClassPairTests
{
    private const uint ClassSolo = 13, ClassTeam = 14;

    private static PlayerConn Wired() =>
        new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20, MinBars = 0 };

    private static void LivePairSettings(Matchmaker mm)
    {
        mm.NoCpuPartner = true;
        mm.PairPracticeSearch = true;
        mm.PairNeverCpu = true;
        mm.PlaceCpuPartnerTeams = true;
        mm.CrossWorldTeamRooms = false;
        mm.RoomEndLog = true;
        mm.PairSearchLog = true;
        mm.StaleAfter = 1e6;
        mm.TeamUpWaitPracticeRoster = true;
        mm.TeamUpCancelGraceSeconds = 30;
    }

    private static (FedWorld W, FedServer La, FedServer Tw, FedServer Fr) Three(double crossAfter = 2)
    {
        var w = new FedWorld();
        var la = w.Add("la", 101, crossAfter: crossAfter, mmTweak: LivePairSettings);
        var tw = w.Add("tw", 202, crossAfter: crossAfter, mmTweak: LivePairSettings);
        var fr = w.Add("fr", 303, crossAfter: crossAfter, mmTweak: LivePairSettings);
        w.Start();
        return (w, la, tw, fr);
    }

    private static Request.EntryMatching TeamOf(uint apply, uint world, Client leader, uint leaderAm, Client partner, uint partnerAm)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = leader, MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = leaderAm },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world },
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        e.Groups.Add(new Request.EntryMatching.Group
        {
            Client = partner, Player = new Player { BanapassportAmId = partnerAm },
        });
        return e;
    }

    /// <summary>Four class-solo humans make one XMATCH room; CheckMatching marks it fetched (like a real match).</summary>
    private static async Task<(uint N1, uint Am1, Client C1, uint N2, uint N3, uint Am3, Client C3, uint N4, uint Room)>
        FourSoloMatch(FedWorld w, FedServer la, FedServer tw, FedServer fr)
    {
        var c1 = w.Enter(la, ClassSolo, Wired());
        var c2 = w.Enter(la, ClassSolo, Wired());
        var c3 = w.Enter(tw, ClassSolo, Wired());
        var c4 = w.Enter(fr, ClassSolo, Wired());
        await w.Pump(6);
        var room = w.Room(la, c1.Node);
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.Equal(room.RoomId, w.Room(la, c2.Node)!.RoomId);
        Assert.Equal(room.RoomId, w.Room(tw, c3.Node)!.RoomId);
        Assert.Equal(room.RoomId, w.Room(fr, c4.Node)!.RoomId);
        // fetch on every home (CheckMatching)
        Assert.NotNull(w.Room(la, c1.Node));
        Assert.NotNull(w.Room(la, c2.Node));
        Assert.NotNull(w.Room(tw, c3.Node));
        Assert.NotNull(w.Room(fr, c4.Node));
        return (c1.Node, c1.Am, c1.E.Myclient, c2.Node, c3.Node, c3.Am, c3.E.Myclient, c4.Node, room.RoomId);
    }

    [Fact]
    public async Task SoloTicketWithOurCardIsStillRefused()
    {
        var (w, la, tw, _) = Three();
        await w.Pump(1);
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = FedWorld.Cl(77777), MatchingTimeout = 600,
            Myplayer = new Player { BanapassportAmId = 101_000_555 },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = 20 },
        };
        var n = la.Mm.IngestTickets(tw.Key.ServerId, new[]
        {
            new FedTicketIn("t1spoofspoofspoof", e, 30, Array.Empty<PlayerConn>(), Array.Empty<string>()),
        }, w.Now(), tw.Block);
        Assert.Equal(0, n);
        Assert.Equal(0, la.Mm.RemoteTicketCount());
        Assert.Contains(la.Log, l => l.Contains("refused") && l.Contains("ours"));
    }

    [Fact]
    public async Task TeamTicketLedByOurCardIsRefused()
    {
        var (w, la, tw, _) = Three();
        await w.Pump(1);
        var e = TeamOf(1, ClassTeam, FedWorld.Cl(1), 101_000_555, FedWorld.Cl(2), 202_000_001);
        var n = la.Mm.IngestTickets(tw.Key.ServerId, new[]
        {
            new FedTicketIn("t1leadwithourcardx", e, 5, Array.Empty<PlayerConn>(), Array.Empty<string>()),
        }, w.Now(), tw.Block);
        Assert.Equal(0, n);
        Assert.Contains(la.Log, l => l.Contains("refused") && l.Contains("ours"));
    }

    [Fact]
    public async Task SplitHomeClassTeam_EndsLeftoverXmatch_AndBothHomesSeeTheSearch()
    {
        var (w, la, tw, fr) = Three();
        var (n1, am1, c1, _, n3, am3, c3, _, oldRoom) = await FourSoloMatch(w, la, tw, fr);
        w.Offset += 30;   // results screen

        // cab 2 and cab 4 come back solo (like after the 11:28 match); cab 1 does not re-enter on LA
        var cab2again = w.Enter(la, ClassSolo, Wired());
        w.Enter(fr, ClassSolo, Wired());

        // cab 3 (Taipei) enters class-team with cab 1 (LA node + card) as partner — only the leader's home sees EntryMatching
        var team = TeamOf(2, ClassTeam, c3, am3, c1, am1);
        Assert.Equal(ErrorCode.Success, tw.Mm.Entry(team, w.Now()));

        await w.Pump(4);

        // LA closed cab 1's leftover XMATCH membership
        Assert.Contains(la.Log, l => l.Contains("ROOM-END") && l.Contains($"node={n1}") && l.Contains($"room={oldRoom}"));
        Assert.Contains(la.Log, l => l.Contains("PAIR-SEARCH federated") && l.Contains($"local={n1}"));

        // both homes (and the third server) agree the pair is searching: no room, Check is WAIT (Success, no room)
        var laCheck = la.Mm.Check(n1, w.Now());
        Assert.Equal(ErrorCode.Success, laCheck.Code);
        Assert.Null(laCheck.Room);
        var twCheck = tw.Mm.Check(n3, w.Now());
        Assert.Equal(ErrorCode.Success, twCheck.Code);
        Assert.Null(twCheck.Room);
        Assert.True(la.Mm.RemoteTicketCount() >= 1);
        Assert.True(fr.Mm.RemoteTicketCount() >= 1);

        // cab 2's new solo search must not have been yoked into the pair
        Assert.Null(w.Room(la, cab2again.Node));
    }

    [Fact]
    public async Task SplitHomeClassTeam_HoldsPast28s_IgnoresSolos_ThenMatchesAnotherTeam()
    {
        var (w, la, tw, fr) = Three();
        var (n1, am1, c1, _, n3, am3, c3, _, _) = await FourSoloMatch(w, la, tw, fr);
        w.Offset += 30;
        w.Enter(la, ClassSolo, Wired());
        w.Enter(fr, ClassSolo, Wired());
        Assert.Equal(ErrorCode.Success, tw.Mm.Entry(TeamOf(2, ClassTeam, c3, am3, c1, am1), w.Now()));
        await w.Pump(4);

        // wait past the in-game ~28s pair timer; server must keep the pair queued with no CPU room
        w.Offset += 35;
        await w.Pump(4);
        Assert.Null(tw.Mm.Check(n3, w.Now()).Room);
        Assert.Null(la.Mm.Check(n1, w.Now()).Room);
        Assert.Contains(tw.Log, l => l.Contains("practice-search") && l.Contains("no CPU fill"));
        // real CPU-room construction (the practice-search line mentions "no CPU fill" on purpose)
        Assert.DoesNotContain(tw.Log, l =>
            l.Contains("LoneTeam") || l.Contains("teammates vs") || l.Contains("humans-vs-CPU") ||
            l.Contains("vs 2 CPU") || l.Contains("CPU stand-ins") || l.Contains("CPU room "));
        Assert.DoesNotContain(tw.Log, l => l.Contains("cross-world"));
        Assert.DoesNotContain(la.Log, l => l.Contains("cross-world"));

        // two more solos in class-solo still must not merge with the pair (CrossWorldTeamRooms is off)
        w.Enter(la, ClassSolo, Wired());
        w.Enter(fr, ClassSolo, Wired());
        await w.Pump(4);
        Assert.Null(tw.Mm.Check(n3, w.Now()).Room);
        Assert.DoesNotContain(tw.Log, l => l.Contains("cross-world"));

        // a second class-team (both humans on France) arrives: 4-human XMATCH, no CPU, no solo mix
        var other = w.Enter(fr, ClassTeam, Wired(), team: true, partnerConn: Wired(), waited: 20);
        await w.Pump(6);
        var got = tw.Mm.Check(n3, w.Now()).Room ?? fr.Mm.Check(other.Node, w.Now()).Room;
        Assert.NotNull(got);
        Assert.Equal(4, got!.Humans);
        var nodes = got.Clients.Select(c => c.Client.NodeId).ToHashSet();
        Assert.Contains(n1, nodes);
        Assert.Contains(n3, nodes);
        Assert.Contains(other.Node, nodes);
        Assert.Contains(other.E.Groups[0].Client.NodeId, nodes);
        Assert.DoesNotContain(got.Clients, c => !Matchmaker.Unit.IsHuman(c.Client));
        Assert.Contains(tw.Log.Concat(fr.Log).Concat(la.Log), l => l.Contains("XMATCH"));
    }
    // Live cab cards are issued by the shared PC card server, so Banapassport AMs are not in
    // any VPS FedRoomBlock (wire 2383/3055/3677 vs AMs 2078/2131/2133/2146 million-blocks).
    private const uint PubAm1 = 2_133_000_001, PubAm2 = 2_131_000_002, PubAm3 = 2_146_000_003, PubAm4 = 2_078_000_004;

    private static Request.EntryMatching SoloOf(uint apply, uint world, Client c, uint am)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = c, MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world },
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        return e;
    }

    /// <summary>
    /// 2026-11-25 12:35 PT: after a 4-human class-solo XMATCH, cab 1 (LA) and cab 4 (Paris)
    /// teamed up from the results screen (continue EntryMatching, same node ids, public AMs).
    /// Cab 2 reentered the leftover XMATCH room as a solo first. The pair ticket must still
    /// be exported immediately (not after CrossAfterSeconds) and LA must ROOM-END cab 1.
    /// </summary>
    [Fact]
    public async Task ResultsScreenTeamUp_PublicCardAms_EndsLeftoverHostRoom_Immediately()
    {
        var (w, la, tw, fr) = Three(crossAfter: 30);
        var c1 = FedWorld.Cl(3262);
        var c2 = FedWorld.Cl(3264);
        var c3 = FedWorld.Cl(1244);
        var c4 = FedWorld.Cl(1575);
        la.Conns[PubAm1] = Wired();
        la.Conns[PubAm2] = Wired();
        tw.Conns[PubAm3] = Wired();
        fr.Conns[PubAm4] = Wired();
        Assert.Equal(ErrorCode.Success, la.Mm.Entry(SoloOf(7, ClassSolo, c1, PubAm1), w.Now() - 40));
        Assert.Equal(ErrorCode.Success, la.Mm.Entry(SoloOf(11, ClassSolo, c2, PubAm2), w.Now() - 40));
        Assert.Equal(ErrorCode.Success, tw.Mm.Entry(SoloOf(10, ClassSolo, c3, PubAm3), w.Now() - 40));
        Assert.Equal(ErrorCode.Success, fr.Mm.Entry(SoloOf(6, ClassSolo, c4, PubAm4), w.Now() - 40));
        await w.Pump(6);
        var oldRoom = w.Room(la, c1.NodeId)!.RoomId;
        Assert.Equal(4, w.Room(la, c1.NodeId)!.Humans);
        Assert.Equal(oldRoom, w.Room(fr, c4.NodeId)!.RoomId);
        w.Offset += 30;   // results screen

        // cab 2 and cab 3 come back solo on the same nodes, like the 12:35 reentries
        Assert.Equal(ErrorCode.Success, la.Mm.Entry(SoloOf(12, ClassSolo, c2, PubAm2), w.Now()));
        Assert.Equal(ErrorCode.Success, tw.Mm.Entry(SoloOf(11, ClassSolo, c3, PubAm3), w.Now()));

        // cab 4 (Paris) is the results-screen team leader; cab 1 (LA) is only in Groups
        Assert.Equal(ErrorCode.Success, fr.Mm.Entry(TeamOf(7, ClassTeam, c4, PubAm4, c1, PubAm1), w.Now()));
        await w.Pump(4);   // CrossAfter is 30s; must federate immediately

        Assert.Contains(la.Log, l => l.Contains("ROOM-END") && l.Contains($"node={c1.NodeId}") && l.Contains($"room={oldRoom}"));
        Assert.Contains(la.Log, l => l.Contains("PAIR-SEARCH federated") && l.Contains($"local={c1.NodeId}"));
        Assert.Equal(ErrorCode.Success, la.Mm.Check(c1.NodeId, w.Now()).Code);
        Assert.Null(la.Mm.Check(c1.NodeId, w.Now()).Room);
        Assert.Null(fr.Mm.Check(c4.NodeId, w.Now()).Room);
        Assert.True(la.Mm.RemoteTicketCount() >= 1);
        // cab 2's solo reentry must not be pulled into the pair
        var cab2Room = w.Room(la, c2.NodeId);
        Assert.True(cab2Room == null || !cab2Room.Clients.Any(c => c.Client.NodeId == c1.NodeId || c.Client.NodeId == c4.NodeId));
    }

    [Fact]
    public async Task Split_home_waiting_pair_gets_the_practice_roster_on_both_homes()
    {
        var (w, la, tw, _) = Three(crossAfter: 2);
        var c1 = FedWorld.Cl(88001);
        c1.GlobalIpaddress = "203.0.113.9"; c1.GlobalPort = 48001;
        c1.LocalIpaddress = "192.168.1.10"; c1.LocalPort = 48001;
        var c3 = FedWorld.Cl(88003);
        c3.GlobalIpaddress = "203.0.113.9"; c3.GlobalPort = 48003;
        c3.LocalIpaddress = "192.168.1.12"; c3.LocalPort = 48003;
        var am1 = w.Am(la); var am3 = w.Am(tw);
        Assert.Equal(ErrorCode.Success, la.Mm.Entry(TeamOf(2, ClassTeam, c1, am1, c3, am3), w.Now()));
        await w.Pump(6);
        Assert.Equal(ErrorCode.Success, la.Mm.Check(c1.NodeId, w.Now()).Code);
        Assert.Null(la.Mm.Check(c1.NodeId, w.Now()).Room);
        var fromLa = la.Mm.PracticeRosterFor(c1.NodeId, w.Now());
        Assert.NotNull(fromLa);
        Assert.Equal(2, fromLa!.Count);
        Assert.Equal("192.168.1.12", fromLa.First(x => x.Client.NodeId == c3.NodeId).Client.GlobalIpaddress);
        Assert.Equal(ErrorCode.Success, tw.Mm.Check(c3.NodeId, w.Now()).Code);
        Assert.Null(tw.Mm.Check(c3.NodeId, w.Now()).Room);
        var fromTw = tw.Mm.PracticeRosterFor(c3.NodeId, w.Now());
        Assert.NotNull(fromTw);
        Assert.Equal(2, fromTw!.Count);
        Assert.Equal("192.168.1.10", fromTw.First(x => x.Client.NodeId == c1.NodeId).Client.GlobalIpaddress);
        Assert.True(tw.Mm.RemoteTicketCount() >= 1);
        Assert.DoesNotContain(la.Log, l => l.Contains("XMATCH"));
        Assert.DoesNotContain(tw.Log, l => l.Contains("XMATCH"));
    }
}
