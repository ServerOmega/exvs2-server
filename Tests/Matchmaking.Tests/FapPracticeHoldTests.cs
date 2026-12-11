using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>
/// 2026-11-26: leftover Find-a-Partner pairs that re-enter class-team together before practice has started
/// must wait PairPracticeDwellSeconds (default 30, from the 2-player room fetch) before a 4-human room is
/// committed; a re-entry out of a still-loading 4-human room is rejected; ended rooms are never returned.
/// CrossWorldTeamRooms stays false. Pairs never face solos and never get CPU fill.
/// </summary>
public class FapPracticeHoldTests
{
    private const uint ClassTeam = 14, ClassSolo = 13;
    private uint _node = 41000;

    private static Client Cl(uint node, string? ip = null)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"H{node}", LocId = "JPN0JPN1", PrefCode = 13,
            GlobalIpaddress = ip ?? "203.0.113.1",
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private static Request.EntryMatching Solo(uint node, uint world, uint apply = 1, string? ip = null)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cl(node, ip), MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = node },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        return e;
    }

    private static Request.EntryMatching Team(uint leader, uint member, uint apply = 1, uint world = ClassTeam, string? ip = null,
        Client? leaderCl = null, Client? memberCl = null)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = leaderCl ?? Cl(leader, ip), MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = leader },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Groups.Add(new Request.EntryMatching.Group
        {
            Client = memberCl ?? Cl(member, ip),
            Player = new Player { BanapassportAmId = member }
        });
        return e;
    }

    private static Matchmaker New(List<string> log, double dwell = 30, bool practice = true) =>
        new(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3,
            NoCpuPartner = true,
            ContinuePairMode = Matchmaker.ContinuePairPolicy.VsCpu,
            ContinuePairSeconds = 18,
            ContinuePairScope = Matchmaker.ContinuePairScopeKind.AnyDuo,
            CrossWorldTeamRooms = false,
            LoneTeamVsCpu = false,
            PairNeverCpu = true,
            PairPracticeSearch = practice,
            PairPracticeDwellSeconds = dwell,
            PairSearchLog = true,
            RoomEndLog = true,
            PairHoldMaxSeconds = 20,
            Log = log.Add,
        };

    private (uint A, uint B, uint C, uint D) NextFour()
    {
        uint a = _node += 2, b = _node += 2, c = _node += 2, d = _node += 2;
        return (a, b, c, d);
    }

    /// <summary>Two Find-a-Partner solos form a 2-human pair room and both fetch it at <paramref name="fetchAt"/>.</summary>
    private static uint FormFetchedPair(Matchmaker mm, uint a, uint b, double enterAt, double fetchAt)
    {
        Assert.Equal(ErrorCode.Success, mm.Entry(Solo(a, Matchmaker.RankedRecruitWorld), enterAt));
        Assert.Equal(ErrorCode.Success, mm.Entry(Solo(b, Matchmaker.RankedRecruitWorld), enterAt));
        var ra = mm.Check(a, fetchAt).Room;
        var rb = mm.Check(b, fetchAt).Room;
        Assert.NotNull(ra);
        Assert.Equal(2, ra!.Humans);
        Assert.Equal(ra.RoomId, rb!.RoomId);
        Assert.DoesNotContain(ra.Clients, x => !Matchmaker.Unit.IsHuman(x.Client));
        return ra.RoomId;
    }

    [Fact]
    public void Dwell_default_is_30_and_zero_forms_the_four_human_room_immediately()
    {
        Assert.Equal(30, new Matchmaker(3, true, 15, 1).PairPracticeDwellSeconds);
        var log = new List<string>();
        var mm = New(log, dwell: 0);
        var (a, b, c, d) = NextFour();
        FormFetchedPair(mm, a, b, 0, 3);
        FormFetchedPair(mm, c, d, 0, 3);
        mm.Entry(Team(a, b, apply: 2), 14);
        mm.Entry(Team(c, d, apply: 2), 14);
        var room = mm.Check(a, 14.1).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.DoesNotContain(room.Clients, x => !Matchmaker.Unit.IsHuman(x.Client));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // [2026-12-09 fast room fail] team re-entries keep the room even with ReleaseRoomOnReentry on
    public void AllLa_1037_two_leftover_pairs_reentering_at_14s_wait_until_dwell_then_one_four_human_room(bool releaseOnReentry)
    {
        // 10:37 PT all-LA: 2-player rooms at t=0, fetch at t=3, both pairs re-enter class-team at t=14.
        // With the dwell, CheckMatching stays WAIT until fetch+30 (t=33). No second room if they
        // re-enter again while the 4-human match is still loading.
        var log = new List<string>();
        var mm = New(log);
        mm.ReleaseRoomOnReentry = releaseOnReentry;
        var (a, b, c, d) = NextFour();
        FormFetchedPair(mm, a, b, 0, 3);
        FormFetchedPair(mm, c, d, 0, 3);

        mm.Entry(Team(a, b, apply: 2), 14);
        mm.Entry(Team(c, d, apply: 2), 14);
        Assert.Null(mm.Check(a, 14.1).Room);
        Assert.Null(mm.Check(c, 14.1).Room);
        Assert.Contains(log, l => l.Contains("practice-dwell") && l.Contains("answer=WAIT"));
        Assert.DoesNotContain(log, l => l.Contains("vs-cpu") || l.Contains("CPU stand-in") || l.Contains("team vs 2 CPU"));
        Assert.False(mm.CrossWorldTeamRooms);

        Assert.Null(mm.Check(a, 32.9).Room);
        var room = mm.Check(a, 33.0).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.DoesNotContain(room.Clients, x => !Matchmaker.Unit.IsHuman(x.Client));
        var id = room.RoomId;
        // only the leaders poll, as after a class-team re-entry
        Assert.Equal(id, mm.Check(c, 33.1).Room!.RoomId);
        Assert.Equal(1, log.Count(l => l.StartsWith("MATCH room=") && l.Contains("class-team") && l.Contains("humans=4/4")));

        // 10:37:45: both pairs re-entered the still-loading 4-human room at +18.7 s. Keep that room.
        Assert.Equal(ErrorCode.Success, mm.Entry(Team(a, b, apply: 3), 51.7));
        Assert.Equal(ErrorCode.Success, mm.Entry(Team(c, d, apply: 3), 51.7));
        var kept = mm.Check(a, 51.8).Room;
        Assert.NotNull(kept);
        Assert.Equal(id, kept!.RoomId);
        Assert.Equal(id, mm.Check(c, 51.8).Room!.RoomId);
        Assert.Contains(log, l => l.Contains("reject-reentry") && l.Contains($"room={id}"));
        Assert.Equal(1, log.Count(l => l.StartsWith("MATCH room=") && l.Contains("class-team") && l.Contains("humans=4/4")));
    }

    [Fact]
    public void Nov25_single_leftover_pair_waits_in_practice_then_meets_a_second_ready_pair()
    {
        // 2026-11-25 12:17–12:23 PT: one leftover pair re-entered class-team and waited ~90 s in
        // practice (29 polls) until a 4-player class match was offered. That path must still work.
        var log = new List<string>();
        var mm = New(log);
        var (a, b, c, d) = NextFour();
        FormFetchedPair(mm, a, b, 0, 3);
        mm.Entry(Team(a, b, apply: 2), 22);
        Assert.Null(mm.Check(a, 22.2).Room);
        Assert.Null(mm.Check(a, 60).Room);
        Assert.Null(mm.Check(a, 112).Room);
        Assert.DoesNotContain(log, l => l.Contains("vs-cpu") || l.Contains("CPU stand-in"));
        Assert.False(mm.CrossWorldTeamRooms);

        // Second leftover pair has already had its 30 s of practice (fetch at 80, re-enter at 112).
        FormFetchedPair(mm, c, d, 77, 80);
        mm.Entry(Team(c, d, apply: 2), 112);
        var room = mm.Check(a, 112).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.DoesNotContain(room.Clients, x => !Matchmaker.Unit.IsHuman(x.Client));
        var nodes = room.Clients.Select(x => x.Client.NodeId).ToHashSet();
        Assert.True(nodes.SetEquals(new[] { a, b, c, d }));
    }

    [Fact]
    public void Class_solos_are_never_placed_with_a_leftover_pair_during_or_after_the_dwell()
    {
        var log = new List<string>();
        var mm = New(log);
        var (a, b, s1, s2) = NextFour();
        FormFetchedPair(mm, a, b, 0, 3);
        mm.Entry(Team(a, b, apply: 2), 14);
        mm.Entry(Solo(s1, ClassSolo), 15);
        mm.Entry(Solo(s2, ClassSolo), 15);
        Assert.Null(mm.Check(a, 33).Room);
        Assert.Null(mm.Check(a, 60).Room);
        Assert.Null(mm.Check(s1, 60).Room);
        Assert.DoesNotContain(log, l => l.Contains("vs-cpu") || l.Contains("cross-world"));
        Assert.False(mm.CrossWorldTeamRooms);
    }

    [Fact]
    public void CheckMatching_and_EntryMatching_never_return_an_ended_two_player_room()
    {
        var log = new List<string>();
        var mm = New(log);
        var (a, b, _, _) = NextFour();
        var two = FormFetchedPair(mm, a, b, 0, 3);
        mm.Entry(Team(a, b, apply: 2), 14);
        var check = mm.Check(a, 14.1);
        Assert.Null(check.Room);
        Assert.Equal(ErrorCode.Success, check.Code);
        // A retry of the finished Find-a-Partner entry must not be handed the torn-down 2-player room.
        Assert.Equal(ErrorCode.Success, mm.Entry(Solo(a, Matchmaker.RankedRecruitWorld, apply: 1), 15));
        var again = mm.Check(a, 15.1).Room;
        if (again != null) Assert.NotEqual(two, again.RoomId);
        Assert.Contains(log, l => l.Contains($"ROOM-SUMMARY room={two}") || l.Contains($"ROOM-END room={two}"));
    }

    [Fact]
    public void IssueNodeId_closes_an_abandoned_four_human_room_for_the_same_public_ip()
    {
        var log = new List<string>();
        var mm = New(log);
        var (a, b, c, d) = NextFour();
        FormFetchedPair(mm, a, b, 0, 3);
        FormFetchedPair(mm, c, d, 0, 3);
        mm.Entry(Team(a, b, apply: 2), 14);
        mm.Entry(Team(c, d, apply: 2), 14);
        var room = mm.Check(a, 33).Room;
        Assert.NotNull(room);
        mm.Check(c, 33);
        var id = room!.RoomId;
        // After MatchedKeep (60 s) Sweep drops the live units without RoomEnd, leaving a leftover room.
        // IssueNodeId from the same public IP then closes it so it can never be handed out again.
        var later = 33 + 61;
        Assert.NotEqual(id, mm.Check(a + 9999, later).Room?.RoomId ?? 0);
        mm.RegisterIssued(new uint[] { a + 1000, a + 1001 }, "203.0.113.1", later);
        Assert.Contains(log, l => l.Contains("abandoned-reregister") && l.Contains($"room={id}"));
        var after = mm.Check(a, later + 0.1);
        if (after.Room != null) Assert.NotEqual(id, after.Room.RoomId);
        Assert.DoesNotContain(log, l => l.Contains("vs-cpu"));
    }

    [Fact]
    public async Task Federated_1022_two_cross_home_pairs_reentering_at_14s_do_not_commit_a_four_human_room()
    {
        // 10:22 PT mixed-home: cab 3+2 and cab 4+1 formed 2-player rooms, then re-entered class-team
        // ~14–23 s later. LA committed a 4-human room that Paris and Taipei never received. With the
        // dwell, no 4-human class-team room is created at that time.
        static PlayerConn Wired() =>
            new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20, MinBars = 0 };

        void Live(Matchmaker mm)
        {
            mm.NoCpuPartner = true;
            mm.PairPracticeSearch = true;
            mm.PairPracticeDwellSeconds = 30;
            mm.PairNeverCpu = true;
            mm.PlaceCpuPartnerTeams = true;
            mm.CrossWorldTeamRooms = false;
            mm.RoomEndLog = true;
            mm.PairSearchLog = true;
            mm.StaleAfter = 1e6;
        }

        var w = new FedWorld();
        var la = w.Add("la", 101, crossAfter: 0, mmTweak: Live);
        var tw = w.Add("tw", 202, crossAfter: 0, mmTweak: Live);
        var fr = w.Add("fr", 303, crossAfter: 0, mmTweak: Live);
        w.Start();

        var t0 = w.Now();
        // Pair one at a time so the two LA cabs do not pair with each other.
        // Pair A: leader on LA, partner on Taipei (cabs 4 + 1). Pair B: leader on LA, partner on Paris (cabs 3 + 2).
        var a1 = w.Enter(la, Matchmaker.RankedRecruitWorld, Wired(), waited: 0);
        var a2 = w.Enter(tw, Matchmaker.RankedRecruitWorld, Wired(), waited: 0);
        await w.Pump(8);
        var b1 = w.Enter(la, Matchmaker.RankedRecruitWorld, Wired(), waited: 0);
        var b2 = w.Enter(fr, Matchmaker.RankedRecruitWorld, Wired(), waited: 0);
        await w.Pump(8);

        Matchmaker.Room? PairRoom(FedServer s, uint node) => s.Mm.Check(node, w.Now()).Room;
        var rA = PairRoom(la, a1.Node) ?? PairRoom(tw, a2.Node);
        var rB = PairRoom(la, b1.Node) ?? PairRoom(fr, b2.Node);
        Assert.NotNull(rA);
        Assert.NotNull(rB);
        Assert.Equal(2, rA!.Humans);
        Assert.Equal(2, rB!.Humans);
        // fetch on every home that has the ticket
        foreach (var (s, n) in new[] { (la, a1.Node), (tw, a2.Node), (la, b1.Node), (fr, b2.Node) })
            s.Mm.Check(n, w.Now());

        var fetchAt = w.Now();
        w.Offset += 14;
        var tRe = w.Now();
        Assert.True(tRe - fetchAt >= 14);

        Request.EntryMatching TeamOn(uint apply, (uint Node, uint Am, Request.EntryMatching E) leader,
            (uint Node, uint Am, Request.EntryMatching E) partner)
        {
            var e = new Request.EntryMatching
            {
                ApplyId = apply, Myclient = leader.E.Myclient, MatchingTimeout = 150,
                Myplayer = new Player { BanapassportAmId = leader.Am },
                World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = ClassTeam },
            };
            e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
            e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
            e.Groups.Add(new Request.EntryMatching.Group
            {
                Client = partner.E.Myclient, Player = new Player { BanapassportAmId = partner.Am }
            });
            return e;
        }

        Assert.Equal(ErrorCode.Success, la.Mm.Entry(TeamOn(2, a1, a2), tRe));
        Assert.Equal(ErrorCode.Success, la.Mm.Entry(TeamOn(2, b1, b2), tRe));
        await w.Pump(8);

        bool FourHumanClass(Matchmaker.Room? r) =>
            r is { Humans: 4, World: ClassTeam } && r.Clients.All(x => Matchmaker.Unit.IsHuman(x.Client));

        Assert.False(FourHumanClass(la.Mm.Check(a1.Node, w.Now()).Room));
        Assert.False(FourHumanClass(la.Mm.Check(b1.Node, w.Now()).Room));
        Assert.False(FourHumanClass(tw.Mm.Check(a2.Node, w.Now()).Room));
        Assert.False(FourHumanClass(fr.Mm.Check(b2.Node, w.Now()).Room));
        Assert.DoesNotContain(la.Log, l => l.Contains("vs-cpu") || l.Contains("CPU stand-in"));
        Assert.False(la.Mm.CrossWorldTeamRooms);

        // After the 30 s leftover-practice dwell a 4-human room may form. Delivery to the other
        // homes is a separate federation path; the dwell itself must still have blocked the 10:22 timing.
        w.Offset += 20;
        await w.Pump(8);
        var after = la.Mm.Check(a1.Node, w.Now()).Room;
        Assert.True(FourHumanClass(after),
            "after 30 s leftover practice the two leftover pairs should form one 4-human class-team room");
        Assert.Equal(4, after!.Humans);
        Assert.DoesNotContain(after.Clients, x => !Matchmaker.Unit.IsHuman(x.Client));
    }
}
