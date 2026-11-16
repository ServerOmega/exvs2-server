using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// continue-pair fix 2026-11-15 (4-cab tests 12:45 and 13:19 PT): after a 4-human 2v2 the two idle teammates are
// auto-continued by the game as a pair (EntryMatching apply 2, leader + member = their nodes from the last room).
// With NoCpuPartner they were held, the leader's cabinet cancelled itself after ~30 s and both cabinets went black
// waiting on each other. The matchmaker now answers such a pair before that (Cancel or VsCpu). Fake entries only.
public class ContinuePairTests
{
    private uint _node = 9000;

    private static Client Cl(uint node)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"P{node}", LocId = "JPN0JPN1", PrefCode = 13, GlobalIpaddress = "203.0.113.1",
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private static Request.EntryMatching Entry(uint leader, uint? member = null, uint apply = 1)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cl(leader), MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = leader },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = 23 }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        if (member != null)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(member.Value), Player = new Player { BanapassportAmId = member.Value } });
        return e;
    }

    private static Matchmaker New(Matchmaker.ContinuePairPolicy mode, List<string>? log = null, double postMatch = 1800,
        Matchmaker.ContinuePairScopeKind scope = Matchmaker.ContinuePairScopeKind.Teammates) =>
        new(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3,
            NoCpuPartner = true, ContinuePairMode = mode, ContinuePairSeconds = 20, PostMatchWindow = postMatch,
            ContinuePairScope = scope,
            Log = log == null ? null : log.Add,
        };

    /// <summary>4 solos play one room at t=0; returns (teammates side 0, teammates side 1).</summary>
    private ((uint, uint) Mates0, (uint, uint) Mates1) PlayOneRoom(Matchmaker mm)
    {
        var ids = Enumerable.Range(0, 4).Select(_ => _node += 2).ToList();
        foreach (var id in ids) Assert.Equal(ErrorCode.Success, mm.Entry(Entry(id), 0));
        var room = mm.Check(ids[0], 1).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        var g0 = room.Clients.Where(c => c.GroupId == 0).Select(c => c.Client.NodeId).ToList();
        var g1 = room.Clients.Where(c => c.GroupId == 1).Select(c => c.Client.NodeId).ToList();
        return ((g0[0], g0[1]), (g1[0], g1[1]));
    }

    [Fact]
    public void Idle_teammates_continued_as_a_pair_get_MatchCanceled_before_the_cabinet_gives_up()
    {
        var log = new List<string>();
        var mm = New(Matchmaker.ContinuePairPolicy.Cancel, log);
        var (mates, _) = PlayOneRoom(mm);
        // results at ~400 s, auto-continue entry ~30 s later (like 13:19:28 -> 13:19:59)
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(mates.Item1, mates.Item2, apply: 2), 430));
        var r = mm.Check(mates.Item1, 445);
        Assert.Equal(ErrorCode.Success, r.Code);
        Assert.Null(r.Room);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(mates.Item1, 450).Code);   // 20 s, the cabinet gives up at ~30 s
        Assert.Contains(log, l => l.Contains("continue pair") && l.Contains("drop nodes"));
        // a repeated poll of the cancelled pair keeps getting MATCH_CANCELED, then they may enter again
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(mates.Item1, 451).Code);
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(mates.Item1, mates.Item2, apply: 3), 452));
    }

    [Fact]
    public void VsCpu_mode_gives_the_continuing_pair_a_room_against_two_cpu_stand_ins()
    {
        var mm = New(Matchmaker.ContinuePairPolicy.VsCpu);
        var (mates, _) = PlayOneRoom(mm);
        mm.Entry(Entry(mates.Item1, mates.Item2, apply: 2), 430);
        Assert.Null(mm.Check(mates.Item1, 440).Room);
        var room = mm.Check(mates.Item1, 451).Room;
        Assert.NotNull(room);
        AssertTeamVsTwoStandIns(room!, mates.Item1, mates.Item2);
    }

    /// <summary>The shape the game played at 01:23 PT: both humans group 0, two CPU stand-ins (PCB00000NPC, "N", the
    /// humans' 2nd node ids, no address) group 1. Not the bare 2-client lone-team room the game re-entered from.</summary>
    private static void AssertTeamVsTwoStandIns(Matchmaker.Room room, uint h1, uint h2)
    {
        Assert.Equal(4, room.Clients.Count);
        Assert.Equal(2, room.Humans);
        var g0 = room.Clients.Where(c => c.GroupId == 0).ToList();
        var g1 = room.Clients.Where(c => c.GroupId == 1).ToList();
        Assert.Equal(new[] { h1, h2 }.OrderBy(x => x), g0.Select(c => c.Client.NodeId).OrderBy(x => x));
        Assert.All(g0, c => Assert.True(Matchmaker.Unit.IsHuman(c.Client)));
        Assert.Equal(2, g1.Count);
        Assert.All(g1, c =>
        {
            Assert.False(Matchmaker.Unit.IsHuman(c.Client));
            Assert.Equal(Matchmaker.NpcSerial, c.Client.PcbSerial);
            Assert.Equal("0.0.0.0", c.Client.GlobalIpaddress);
        });
        Assert.Equal(new[] { h1 + 1, h2 + 1 }.OrderBy(x => x), g1.Select(c => c.Client.NodeId).OrderBy(x => x));
    }

    [Fact]
    public void Both_pairs_continuing_still_make_a_four_human_room()
    {
        var mm = New(Matchmaker.ContinuePairPolicy.Cancel);
        var (m0, m1) = PlayOneRoom(mm);
        mm.Entry(Entry(m0.Item1, m0.Item2, apply: 2), 430);
        mm.Entry(Entry(m1.Item1, m1.Item2, apply: 2), 440);
        var room = mm.Check(m0.Item1, 441).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
    }

    [Fact]
    public void A_continuing_pair_plus_two_solos_within_the_wait_make_a_four_human_room()
    {
        var mm = New(Matchmaker.ContinuePairPolicy.Cancel);
        var (mates, _) = PlayOneRoom(mm);
        mm.Entry(Entry(mates.Item1, mates.Item2, apply: 2), 430);
        uint s1 = _node += 2, s2 = _node += 2;
        mm.Entry(Entry(s1), 435);
        mm.Entry(Entry(s2), 436);
        var room = mm.Check(mates.Item1, 437).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
    }

    [Fact]
    public void A_deliberate_duo_is_not_affected()
    {
        var mm = New(Matchmaker.ContinuePairPolicy.Cancel);
        PlayOneRoom(mm);
        uint a = _node += 2, b = _node += 2;   // fresh nodes: a duo picked on TEAM SELECT
        mm.Entry(Entry(a, b), 430);
        var r = mm.Check(a, 460);
        Assert.Equal(ErrorCode.Success, r.Code);                          // keeps waiting for 4 humans (own 150 s timeout)
        Assert.Null(r.Room);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(a, 581).Code);
    }

    [Fact]
    public void Former_opponents_as_a_pair_are_not_a_continuing_pair()
    {
        var mm = New(Matchmaker.ContinuePairPolicy.Cancel);
        var (m0, m1) = PlayOneRoom(mm);
        mm.Entry(Entry(m0.Item1, m1.Item1, apply: 2), 430);
        Assert.Equal(ErrorCode.Success, mm.Check(m0.Item1, 460).Code);
    }

    [Fact]
    public void An_old_room_does_not_count()
    {
        var mm = New(Matchmaker.ContinuePairPolicy.Cancel);
        var (mates, _) = PlayOneRoom(mm);
        mm.Entry(Entry(mates.Item1, mates.Item2, apply: 2), 1000);       // > 900 s after the room
        Assert.Equal(ErrorCode.Success, mm.Check(mates.Item1, 1030).Code);
    }

    [Fact]
    public void Off_keeps_the_old_hold()
    {
        var mm = New(Matchmaker.ContinuePairPolicy.Off);
        var (mates, _) = PlayOneRoom(mm);
        mm.Entry(Entry(mates.Item1, mates.Item2, apply: 2), 430);
        var r = mm.Check(mates.Item1, 470);
        Assert.Equal(ErrorCode.Success, r.Code);
        Assert.Null(r.Room);
    }

    [Fact]
    public void Works_with_post_match_trace_off()
    {
        var mm = New(Matchmaker.ContinuePairPolicy.Cancel, postMatch: 0);
        var (mates, _) = PlayOneRoom(mm);
        mm.Entry(Entry(mates.Item1, mates.Item2, apply: 2), 430);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(mates.Item1, 451).Code);
    }

    // ---- fast MATCH_CANCELED for a "human + CPU partner" entry (4-cab test 13:40-13:46 PT) ----

    private Request.EntryMatching CpuPartnerEntry(uint leader, uint apply = 1)
    {
        var e = Entry(leader, apply: apply);
        var npc = Cl(0);
        npc.PcbSerial = "PCB00000NPC";
        npc.Properties[0].PropertyValue = "N";
        e.Groups.Add(new Request.EntryMatching.Group { Client = npc, Player = new Player { BanapassportAmId = 0 } });
        return e;
    }

    [Fact]
    public void A_cpu_partner_entry_gets_MatchCanceled_after_CpuPartnerCancelSeconds()
    {
        var log = new List<string>();
        var mm = New(Matchmaker.ContinuePairPolicy.VsCpu, log);
        mm.CpuPartnerCancelSeconds = 5;
        uint a = _node += 2;
        Assert.Equal(ErrorCode.Success, mm.Entry(CpuPartnerEntry(a), 100));
        var r = mm.Check(a, 103);
        Assert.Equal(ErrorCode.Success, r.Code);
        Assert.Null(r.Room);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(a, 105.5).Code);
        Assert.Contains(log, l => l.Contains("CPU-partner entry") && l.Contains("drop nodes"));
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(a, 106).Code);           // a retried poll stays cancelled
    }

    [Fact]
    public void After_the_fast_cancel_the_cabinet_re_entering_solo_completes_a_four_human_room()
    {
        var mm = New(Matchmaker.ContinuePairPolicy.VsCpu);
        mm.CpuPartnerCancelSeconds = 5;
        uint a = _node += 2, s1 = _node += 2, s2 = _node += 2, s3 = _node += 2;
        mm.Entry(CpuPartnerEntry(a), 100);
        mm.Entry(Entry(s1), 101); mm.Entry(Entry(s2), 101); mm.Entry(Entry(s3), 101);
        Assert.Null(mm.Check(s1, 102).Room);                                     // 3 humans + a CPU-partner entry: no room
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(a, 106).Code);
        mm.Entry(Entry(a, apply: 2), 108);                                        // re-enters solo
        var room = mm.Check(a, 109).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
    }

    [Fact]
    public void Cpu_partner_cancel_off_keeps_waiting_for_the_cabinet_timeout()
    {
        var mm = New(Matchmaker.ContinuePairPolicy.VsCpu);
        uint a = _node += 2;
        mm.Entry(CpuPartnerEntry(a), 100);
        Assert.Equal(ErrorCode.Success, mm.Check(a, 160).Code);
    }

    [Fact]
    public void Cpu_partner_cancel_does_nothing_without_NoCpuPartner()
    {
        var mm = New(Matchmaker.ContinuePairPolicy.VsCpu);
        mm.NoCpuPartner = false;
        mm.CpuPartnerCancelSeconds = 5;
        uint a = _node += 2;
        mm.Entry(CpuPartnerEntry(a), 100);
        Assert.NotEqual(ErrorCode.MatchCanceled, mm.Check(a, 110).Code);
    }

    [Fact]
    public void VsCpu_at_18s_still_prefers_a_four_human_room()
    {
        var mm = New(Matchmaker.ContinuePairPolicy.VsCpu);
        mm.ContinuePairSeconds = 18;
        var (mates, _) = PlayOneRoom(mm);
        mm.Entry(Entry(mates.Item1, mates.Item2, apply: 2), 430);
        Assert.Null(mm.Check(mates.Item1, 445).Room);
        uint s1 = _node += 2, s2 = _node += 2;
        mm.Entry(Entry(s1), 446); mm.Entry(Entry(s2), 446);
        var room = mm.Check(mates.Item1, 447).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
    }

    [Fact]
    public void VsCpu_at_18s_answers_the_pair_before_the_cabinet_gives_up()
    {
        var mm = New(Matchmaker.ContinuePairPolicy.VsCpu);
        mm.ContinuePairSeconds = 18;
        var (mates, _) = PlayOneRoom(mm);
        mm.Entry(Entry(mates.Item1, mates.Item2, apply: 2), 430);
        Assert.Null(mm.Check(mates.Item1, 447).Room);
        var room = mm.Check(mates.Item1, 448.5).Room;                             // well before ~30 s self-cancel
        Assert.NotNull(room);
        Assert.Equal(2, room!.Humans);
    }

    // ---- duo fix (retest 14:15 PT on 4d855a6): scope AnyDuo, 12 s ----

    private Matchmaker NewAnyDuo(List<string>? log = null)
    {
        var mm = New(Matchmaker.ContinuePairPolicy.VsCpu, log, scope: Matchmaker.ContinuePairScopeKind.AnyDuo);
        mm.ContinuePairSeconds = 12;
        return mm;
    }

    [Fact]
    public void AnyDuo_former_opponents_who_team_up_on_results_get_a_cpu_room_by_the_second_poll()
    {
        // 14:11:41 room 1: cab 4 + cab 1 (g0) vs cab 2 + cab 3 (g1); 14:15:12 cab 1 + cab 2 entered as a team, the
        // leader polled at +3, +18, +33 s and cancelled itself at +34 s (popup, black screen).
        var log = new List<string>();
        var mm = NewAnyDuo(log);
        var (m0, m1) = PlayOneRoom(mm);
        uint lead = m0.Item2, member = m1.Item1;                 // opponents in the last room
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(lead, member, apply: 19), 211));
        Assert.Null(mm.Check(lead, 214).Room);                    // +3 s: still waiting for 4 humans
        var room = mm.Check(lead, 229).Room;                      // +18 s: second poll gets the CPU room
        Assert.NotNull(room);
        AssertTeamVsTwoStandIns(room!, lead, member);
        Assert.Equal(room!.RoomId, mm.Check(member, 230).Room!.RoomId);   // the member's poll sees the same room
        Assert.Contains(log, l => l.Contains("continue pair") && l.Contains("(duo)") && l.Contains("CPU stand-ins"));
    }

    [Fact]
    public void AnyDuo_works_with_no_room_history_after_a_matchmaker_restart()
    {
        // 14:07:43: cab 2 + cab 3 entered as a team 3 min after the VPS restart (no _lastSideByNode)
        var mm = NewAnyDuo();
        uint a = _node += 2, b = _node += 2;
        mm.Entry(Entry(a, b, apply: 3), 100);
        Assert.Null(mm.Check(a, 103).Room);
        var room = mm.Check(a, 118).Room;
        Assert.NotNull(room);
        AssertTeamVsTwoStandIns(room!, a, b);
    }

    [Fact]
    public void AnyDuo_still_prefers_four_humans_within_the_wait()
    {
        var mm = NewAnyDuo();
        uint a = _node += 2, b = _node += 2, s1 = _node += 2, s2 = _node += 2;
        mm.Entry(Entry(a, b), 100);
        mm.Entry(Entry(s1), 105);
        mm.Entry(Entry(s2), 108);
        var room = mm.Check(a, 109).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.All(room.Clients, c => Assert.True(Matchmaker.Unit.IsHuman(c.Client)));
    }

    [Fact]
    public void AnyDuo_two_duos_make_a_four_human_room()
    {
        var mm = NewAnyDuo();
        uint a = _node += 2, b = _node += 2, c = _node += 2, d = _node += 2;
        mm.Entry(Entry(a, b), 100);
        mm.Entry(Entry(c, d), 104);
        var room = mm.Check(a, 105).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
    }

    [Fact]
    public void AnyDuo_does_not_touch_solos_or_cpu_partner_entries()
    {
        var mm = NewAnyDuo();
        uint s = _node += 2, c = _node += 2;
        mm.Entry(Entry(s), 100);
        mm.Entry(CpuPartnerEntry(c), 100);
        Assert.Null(mm.Check(s, 130).Room);                       // a solo keeps waiting for 4 humans
        Assert.Null(mm.Check(c, 130).Room);                       // CPU-partner entry is never placed (fast cancel off here)
    }

    [Fact]
    public void AnyDuo_cancels_instead_of_a_bare_lone_team_room_when_no_stand_in_node_is_free()
    {
        var log = new List<string>();
        var mm = NewAnyDuo(log);
        uint a = _node += 2;
        uint b = a + 1;                                           // b is a's 2nd node id: one stand-in id is taken
        uint s = b + 1;                                           // and b's 2nd id is a waiting solo
        mm.Entry(Entry(s), 100);
        mm.Entry(Entry(a, b), 100);
        _node = s + 2;
        Assert.Null(mm.Check(a, 103).Room);
        var r = mm.Check(a, 113);
        Assert.Null(r.Room);
        Assert.Equal(ErrorCode.MatchCanceled, r.Code);
        Assert.True(log.Any(l => l.Contains("no free 2nd node id")), string.Join("\n", log));
        Assert.DoesNotContain(log, l => l.Contains("lone-team-vs-cpu"));
    }

    [Fact]
    public void AnyDuo_cancel_mode_cancels_any_duo_at_the_threshold()
    {
        var mm = New(Matchmaker.ContinuePairPolicy.Cancel, scope: Matchmaker.ContinuePairScopeKind.AnyDuo);
        mm.ContinuePairSeconds = 12;
        uint a = _node += 2, b = _node += 2;
        mm.Entry(Entry(a, b), 100);
        Assert.Equal(ErrorCode.Success, mm.Check(a, 103).Code);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(a, 118).Code);
    }

    // ---- PlaceCpuPartnerTeams (retest 14:17-14:21 PT: cab 1 re-entered with its CPU wingman 20+ times) ----

    private Matchmaker NewPlace()
    {
        var mm = NewAnyDuo();
        mm.CpuPartnerCancelSeconds = 5;
        mm.PlaceCpuPartnerTeams = true;
        return mm;
    }

    [Fact]
    public void A_cpu_partner_team_plus_two_solos_make_a_full_room_with_the_solos_together()
    {
        // 22:21: queue = 1210 (+N), 1208, 1212 (+1216 on and off) -> before: NOCPU hold forever
        var mm = NewPlace();
        uint c = _node += 2, s1 = _node += 2, s2 = _node += 2;
        mm.Entry(CpuPartnerEntry(c), 100);
        mm.Entry(Entry(s1), 101);
        mm.Entry(Entry(s2), 102);
        var room = mm.Check(s1, 103).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Clients.Count);
        Assert.Equal(3, room.Humans);
        var cg = room.Clients.First(x => x.Client.NodeId == c).GroupId;
        var cpu = room.Clients.Single(x => !Matchmaker.Unit.IsHuman(x.Client));
        Assert.Equal(cg, cpu.GroupId);                                            // its own CPU wingman, same side
        Assert.All(room.Clients.Where(x => x.Client.NodeId == s1 || x.Client.NodeId == s2), x => Assert.NotEqual(cg, x.GroupId));
        Assert.Equal(room.RoomId, mm.Check(c, 104).Room!.RoomId);
    }

    [Fact]
    public void A_cpu_partner_team_is_not_fast_cancelled_while_placement_is_on()
    {
        var mm = NewPlace();
        uint c = _node += 2;
        mm.Entry(CpuPartnerEntry(c), 100);
        Assert.Equal(ErrorCode.Success, mm.Check(c, 110).Code);
    }

    [Fact]
    public void A_cpu_partner_team_vs_a_duo_makes_a_full_room()
    {
        var mm = NewPlace();
        uint c = _node += 2, a = _node += 2, b = _node += 2;
        mm.Entry(CpuPartnerEntry(c), 100);
        mm.Entry(Entry(a, b), 101);
        var room = mm.Check(a, 102).Room;                                         // before the duo's 12 s CPU-room timer
        Assert.NotNull(room);
        Assert.Equal(3, room!.Humans);
        Assert.Equal(1, room.Clients.Count(x => !Matchmaker.Unit.IsHuman(x.Client)));
    }

    [Fact]
    public void A_cpu_partner_team_never_gets_a_short_handed_room()
    {
        var mm = NewPlace();
        uint c = _node += 2, s1 = _node += 2;
        mm.Entry(CpuPartnerEntry(c), 100);
        mm.Entry(Entry(s1), 100);
        Assert.Null(mm.Check(c, 140).Room);                                       // a solo would need a CPU partner
        Assert.Null(mm.Check(s1, 140).Room);
    }

    [Fact]
    public void Four_humans_are_preferred_over_a_cpu_partner_team()
    {
        // a CPU-partner team never takes a seat four humans already filled (Score also ranks all-human rooms first)
        var mm = NewPlace();
        uint c = _node += 2, s1 = _node += 2, s2 = _node += 2, s3 = _node += 2, s4 = _node += 2;
        mm.Entry(Entry(s1), 100);
        mm.Entry(Entry(s2), 100);
        mm.Entry(Entry(s3), 100);
        mm.Entry(Entry(s4), 100);
        mm.Entry(CpuPartnerEntry(c), 100);
        var room = mm.Check(s1, 101).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.Null(mm.Check(c, 101).Room);
        Assert.Equal(ErrorCode.Success, mm.Check(c, 101).Code);                   // still waiting, not cancelled
    }

    [Fact]
    public void Placement_off_keeps_the_old_refusal()
    {
        var mm = NewAnyDuo();
        uint c = _node += 2, s1 = _node += 2, s2 = _node += 2;
        mm.Entry(CpuPartnerEntry(c), 100);
        mm.Entry(Entry(s1), 101);
        mm.Entry(Entry(s2), 102);
        Assert.Null(mm.Check(s1, 103).Room);
    }

    // ---- SoloPairVsCpu (retest 22:32-22:47Z: the losers came back as two solos and sat in a NOCPU hold) ----

    private Matchmaker NewSoloPair(List<string>? log = null)
    {
        var mm = NewAnyDuo(log);
        mm.PlaceCpuPartnerTeams = true;
        mm.SoloPairVsCpuSeconds = 12;
        return mm;
    }

    [Fact]
    public void SoloPair_the_retest_cycle_duo_gets_cpu_then_the_returning_losers_get_cpu_too()
    {
        // 22:40:36 room 3, winners 1226+1228 continue as a duo at 22:43:25 (CPU room 22:43:38), losers 1222/1224
        // (a loss ends the play even on free play) re-enter as solos after an automatic card re-read at 22:43:58 (+33 s) -> before: NOCPU hold until the 150 s timeout
        var log = new List<string>();
        var mm = NewSoloPair(log);
        var (win, lose) = PlayOneRoom(mm);
        mm.Entry(Entry(win.Item1, win.Item2, apply: 2), 200);
        var duo = mm.Check(win.Item1, 212).Room;
        Assert.NotNull(duo);
        AssertTeamVsTwoStandIns(duo!, win.Item1, win.Item2);
        mm.Entry(Entry(lose.Item1, apply: 2), 233);
        mm.Entry(Entry(lose.Item2, apply: 2), 233);
        Assert.Null(mm.Check(lose.Item1, 236).Room);                                // NOCPU hold first
        Assert.Null(mm.Check(lose.Item1, 244.9).Room);
        var room = mm.Check(lose.Item1, 245).Room;                                  // both waited 12 s
        Assert.NotNull(room);
        AssertTeamVsTwoStandIns(room!, lose.Item1, lose.Item2);
        Assert.Equal(room.RoomId, mm.Check(lose.Item2, 246).Room!.RoomId);
        Assert.Contains(log, l => l.StartsWith("solo pair: nodes=") && l.Contains("teammates vs 2 CPU stand-ins"));
    }

    [Fact]
    public void SoloPair_waits_until_the_later_solo_has_waited_too()
    {
        var mm = NewSoloPair();
        uint a = _node += 2, b = _node += 2;
        mm.Entry(Entry(a), 100);
        mm.Entry(Entry(b), 120);                                                    // a has waited 20 s already
        Assert.Null(mm.Check(a, 125).Room);
        Assert.Null(mm.Check(b, 131.9).Room);
        var room = mm.Check(b, 132).Room;
        Assert.NotNull(room);
        AssertTeamVsTwoStandIns(room!, a, b);
    }

    [Fact]
    public void SoloPair_a_returning_duo_and_the_two_solos_overlapping_make_a_4_human_room()
    {
        // option (d): the duo from the CPU room and the solo pair re-enter at about the same time
        var mm = NewSoloPair();
        uint a = _node += 2, b = _node += 2, d1 = _node += 2, d2 = _node += 2;
        mm.Entry(Entry(a), 100);
        mm.Entry(Entry(b), 101);
        mm.Entry(Entry(d1, d2, apply: 2), 110);                                    // before the solos' 12 s
        var room = mm.Check(d1, 110).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.Equal(room.RoomId, mm.Check(a, 111).Room!.RoomId);
        var dg = room.Clients.Where(c => c.Client.NodeId == d1 || c.Client.NodeId == d2).Select(c => c.GroupId).Distinct().ToList();
        Assert.Single(dg);                                                           // the duo stays together
    }

    [Fact]
    public void SoloPair_a_duo_arriving_after_the_solos_were_teamed_gets_its_own_cpu_room()
    {
        var mm = NewSoloPair();
        uint a = _node += 2, b = _node += 2, d1 = _node += 2, d2 = _node += 2;
        mm.Entry(Entry(a), 100);
        mm.Entry(Entry(b), 100);
        Assert.NotNull(mm.Check(a, 112).Room);
        mm.Entry(Entry(d1, d2, apply: 2), 115);
        var duo = mm.Check(d1, 127).Room;
        Assert.NotNull(duo);
        AssertTeamVsTwoStandIns(duo!, d1, d2);
    }

    [Fact]
    public void SoloPair_not_with_three_solos_waiting_for_a_fourth()
    {
        var log = new List<string>();
        var mm = NewSoloPair(log);
        uint a = _node += 2, b = _node += 2, c = _node += 2;
        mm.Entry(Entry(a), 100);
        mm.Entry(Entry(b), 100);
        mm.Entry(Entry(c), 100);
        Assert.Null(mm.Check(a, 140).Room);
        Assert.DoesNotContain(log, l => l.StartsWith("solo pair"));
        uint d = _node += 2;
        mm.Entry(Entry(d), 141);
        Assert.Equal(4, mm.Check(a, 141).Room!.Humans);
    }

    [Fact]
    public void SoloPair_a_cpu_partner_team_plus_two_solos_still_gets_the_full_room()
    {
        var mm = NewSoloPair();
        uint c = _node += 2, a = _node += 2, b = _node += 2;
        mm.Entry(Entry(a), 100);
        mm.Entry(Entry(b), 100);
        mm.Entry(CpuPartnerEntry(c), 105);
        var room = mm.Check(a, 106).Room;
        Assert.NotNull(room);
        Assert.Equal(3, room!.Humans);
    }

    [Fact]
    public void SoloPair_off_keeps_the_NOCPU_hold()
    {
        var mm = NewAnyDuo();
        uint a = _node += 2, b = _node += 2;
        mm.Entry(Entry(a), 100);
        mm.Entry(Entry(b), 100);
        Assert.Null(mm.Check(a, 140).Room);
        Assert.Equal(ErrorCode.Success, mm.Check(a, 140).Code);
    }

    [Fact]
    public void SoloPair_cancelled_solo_is_not_paired()
    {
        var mm = NewSoloPair();
        uint a = _node += 2, b = _node += 2;
        mm.Entry(Entry(a), 100);
        mm.Entry(Entry(b), 100);
        mm.Cancel(b, 105, 1);
        Assert.Null(mm.Check(a, 120).Room);
    }

    // ---- SoloPairReturnWait (option d) ----

    private (Matchmaker mm, (uint, uint) win, (uint, uint) lose, uint cpuRoom) CycleUntilSolosWait(List<string> log)
    {
        var mm = NewSoloPair(log);
        mm.SoloPairReturnWaitSeconds = 270;
        var (win, lose) = PlayOneRoom(mm);
        mm.Entry(Entry(win.Item1, win.Item2, apply: 2), 200);
        var duo = mm.Check(win.Item1, 212).Room!;                                   // CPU room at 212
        mm.Entry(Entry(lose.Item1, apply: 2), 233);
        mm.Entry(Entry(lose.Item2, apply: 2), 233);
        Assert.Null(mm.Check(lose.Item1, 250).Room);                                // no solo-pair CPU room: waiting
        Assert.Contains(log, l => l.Contains($"waiting for the players of CPU room {duo.RoomId}"));
        return (mm, win, lose, duo.RoomId);
    }

    [Fact]
    public void SoloPairReturnWait_winners_continuing_as_a_duo_join_the_waiting_solos()
    {
        var log = new List<string>();
        var (mm, win, lose, _) = CycleUntilSolosWait(log);
        mm.Entry(Entry(win.Item1, win.Item2, apply: 3), 340);                       // CPU room won, duo continues
        var room = mm.Check(win.Item1, 340).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.Equal(room.RoomId, mm.Check(lose.Item1, 341).Room!.RoomId);
    }

    [Fact]
    public void SoloPairReturnWait_losers_of_the_cpu_room_re_carding_as_solos_make_four()
    {
        // 22:36:08 CPU room; its players lost; after an automatic card re-read they re-entered as solos at 22:40:02 / 22:40:14 (+234/+246 s)
        var log = new List<string>();
        var (mm, win, lose, _) = CycleUntilSolosWait(log);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(lose.Item1, 384).Code);      // the cabinets' own 150 s timeout
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(lose.Item2, 384).Code);
        mm.Entry(Entry(lose.Item1, apply: 3), 385);                                 // re-entered within ~1 s
        mm.Entry(Entry(lose.Item2, apply: 3), 385);
        Assert.Null(mm.Check(lose.Item1, 400).Room);                                // still waiting (212 + 270)
        mm.Entry(Entry(win.Item1, apply: 3), 446);
        mm.Entry(Entry(win.Item2, apply: 3), 458);
        var room = mm.Check(win.Item2, 458).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
    }

    [Fact]
    public void SoloPairReturnWait_ends_when_the_window_ends_and_nobody_came_back()
    {
        var log = new List<string>();
        var (mm, _, lose, _) = CycleUntilSolosWait(log);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(lose.Item1, 384).Code);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(lose.Item2, 384).Code);
        mm.Entry(Entry(lose.Item1, apply: 3), 385);
        mm.Entry(Entry(lose.Item2, apply: 3), 385);
        Assert.Null(mm.Check(lose.Item1, 481).Room);
        var room = mm.Check(lose.Item1, 482).Room;                                  // 212 + 270
        Assert.NotNull(room);
        AssertTeamVsTwoStandIns(room!, lose.Item1, lose.Item2);
    }

    [Fact]
    public void SoloPairReturnWait_a_solo_pair_does_not_wait_for_its_own_last_cpu_room()
    {
        var mm = NewSoloPair();
        mm.SoloPairReturnWaitSeconds = 270;
        uint a = _node += 2, b = _node += 2;
        mm.Entry(Entry(a), 100);
        mm.Entry(Entry(b), 100);
        Assert.NotNull(mm.Check(a, 112).Room);                                      // their CPU room
        mm.Entry(Entry(a, apply: 2), 260);
        mm.Entry(Entry(b, apply: 2), 260);
        var room = mm.Check(a, 272).Room;
        Assert.NotNull(room);
        AssertTeamVsTwoStandIns(room!, a, b);
    }

    // ---- class match (15:34-15:41 PT): solos in world 13, the winners' continued duo in world 14 ----

    private static Request.EntryMatching EntryW(uint world, uint leader, uint? member = null, uint apply = 1)
    {
        var e = Entry(leader, member, apply);
        e.World.WorldId = world;
        return e;
    }

    private Matchmaker NewClass(List<string> log, bool cross)
    {
        var mm = NewSoloPair(log);
        mm.SoloPairReturnWaitSeconds = 270;
        mm.CrossWorldTeamRooms = cross;
        return mm;
    }

    /// <summary>15:34:58 room 1 (class-solo, 4 solos) -> winners continue as a class-team duo 15:38:27, CPU room at
    /// +12 s (15:38:39); returns (winners, losers, cpu room id).</summary>
    private ((uint, uint) win, (uint, uint) lose, uint cpuRoom) ClassCycle(Matchmaker mm)
    {
        var ids = Enumerable.Range(0, 4).Select(_ => _node += 2).ToList();
        foreach (var id in ids) mm.Entry(EntryW(13, id), 0);
        var room1 = mm.Check(ids[0], 1).Room!;
        Assert.Equal(4, room1.Humans);
        var g0 = room1.Clients.Where(c => c.GroupId == 0).Select(c => c.Client.NodeId).ToList();
        var g1 = room1.Clients.Where(c => c.GroupId == 1).Select(c => c.Client.NodeId).ToList();
        mm.Entry(EntryW(14, g0[0], g0[1], apply: 2), 200);
        var cpu = mm.Check(g0[0], 212).Room!;
        AssertTeamVsTwoStandIns(cpu, g0[0], g0[1]);
        return ((g0[0], g0[1]), (g1[0], g1[1]), cpu.RoomId);
    }

    [Fact]
    public void Class_losers_back_in_class_solo_wait_for_the_class_team_cpu_room()
    {
        // before: 15:39:15/16 solos 1226+1232 got their own CPU room at 15:39:28 (the CPU room was in world 14)
        var log = new List<string>();
        var mm = NewClass(log, cross: false);
        var (_, lose, cpu) = ClassCycle(mm);
        mm.Entry(EntryW(13, lose.Item1, apply: 2), 248);
        mm.Entry(EntryW(13, lose.Item2, apply: 2), 249);
        Assert.Null(mm.Check(lose.Item1, 262).Room);
        Assert.Null(mm.Check(lose.Item2, 262).Room);
        Assert.Contains(log, l => l.Contains($"waiting for the players of CPU room {cpu}"));
        Assert.DoesNotContain(log, l => l.StartsWith("solo pair: nodes=") && l.Contains("teammates vs 2 CPU"));
    }

    [Fact]
    public void Class_cpu_room_losers_coming_back_as_class_solos_make_four()
    {
        // 15:40:11 the duo lost to the CPUs (badge_point -20), save_charge 15:40:36 -> they come back as class solos
        var log = new List<string>();
        var mm = NewClass(log, cross: false);
        var (win, lose, _) = ClassCycle(mm);
        mm.Entry(EntryW(13, lose.Item1, apply: 2), 248);
        mm.Entry(EntryW(13, lose.Item2, apply: 2), 249);
        mm.Entry(EntryW(13, win.Item1, apply: 3), 360);
        mm.Entry(EntryW(13, win.Item2, apply: 3), 362);
        var room = mm.Check(win.Item2, 362).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
    }

    [Fact]
    public void Class_cross_world_on_a_winning_duo_back_in_class_team_meets_the_waiting_solos()
    {
        var log = new List<string>();
        var mm = NewClass(log, cross: true);
        var (win, lose, _) = ClassCycle(mm);
        mm.Entry(EntryW(13, lose.Item1, apply: 2), 248);
        mm.Entry(EntryW(13, lose.Item2, apply: 2), 249);
        Assert.Null(mm.Check(lose.Item1, 262).Room);                                // waiting (CPU room 212)
        mm.Entry(EntryW(14, win.Item1, win.Item2, apply: 3), 340);                 // the duo won and continued
        var room = mm.Check(win.Item1, 340).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.All(room.Clients.Where(c => c.Client.NodeId == win.Item1 || c.Client.NodeId == win.Item2), c => Assert.Equal(0u, c.GroupId));
        Assert.All(room.Clients.Where(c => c.Client.NodeId == lose.Item1 || c.Client.NodeId == lose.Item2), c => Assert.Equal(1u, c.GroupId));
        Assert.Equal(room.RoomId, mm.Check(lose.Item2, 341).Room!.RoomId);
        Assert.Contains(log, l => l.StartsWith("cross-world room: team nodes="));
    }

    [Fact]
    public void Class_cross_world_off_the_duo_still_gets_its_cpu_room_and_the_solos_keep_waiting()
    {
        var log = new List<string>();
        var mm = NewClass(log, cross: false);
        var (win, lose, _) = ClassCycle(mm);
        mm.Entry(EntryW(13, lose.Item1, apply: 2), 248);
        mm.Entry(EntryW(13, lose.Item2, apply: 2), 249);
        mm.Entry(EntryW(14, win.Item1, win.Item2, apply: 3), 340);
        var duo = mm.Check(win.Item1, 352).Room;
        Assert.NotNull(duo);
        AssertTeamVsTwoStandIns(duo!, win.Item1, win.Item2);
        Assert.Null(mm.Check(lose.Item1, 353).Room);
    }

    [Fact]
    public void Class_cross_world_not_with_three_solos_and_a_same_world_duo_room_wins()
    {
        var mm = NewClass(new List<string>(), cross: true);
        uint s1 = _node += 2, s2 = _node += 2, s3 = _node += 2, d1 = _node += 2, d2 = _node += 2;
        mm.Entry(EntryW(13, s1), 100);
        mm.Entry(EntryW(13, s2), 100);
        mm.Entry(EntryW(13, s3), 100);
        mm.Entry(EntryW(14, d1, d2), 101);
        Assert.Null(mm.Check(d1, 102).Room);                                        // 3 class solos: no cross room
        Assert.Null(mm.Check(s1, 102).Room);
        // a class-team opponent duo arriving makes the same-world 2-duo room, the solos stay out of it
        uint e1 = _node += 2, e2 = _node += 2;
        mm.Entry(EntryW(14, e1, e2), 103);
        var room = mm.Check(e1, 103).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.DoesNotContain(room.Clients, c => c.Client.NodeId == s1 || c.Client.NodeId == s2 || c.Client.NodeId == s3);
    }

    [Fact]
    public void Class_solos_do_not_wait_for_a_cpu_room_in_an_unrelated_world()
    {
        var log = new List<string>();
        var mm = NewClass(log, cross: false);
        uint d1 = _node += 2, d2 = _node += 2, a = _node += 2, b = _node += 2;
        mm.Entry(Entry(d1, d2), 100);                                               // mix-match (23) duo
        Assert.NotNull(mm.Check(d1, 112).Room);                                     // its CPU room
        mm.Entry(EntryW(13, a), 120);
        mm.Entry(EntryW(13, b), 120);
        var room = mm.Check(a, 132).Room;
        Assert.NotNull(room);
        AssertTeamVsTwoStandIns(room!, a, b);
    }

    // ---- mix test 15:44-15:58 PT: two-solos-vs-CPU rooms leave the cabinets stuck, so SoloPairVsCpu is off ----

    [Fact]
    public void SoloPairOff_winners_back_as_two_solos_and_losers_48s_later_make_one_4_human_room()
    {
        // 15:51:17 room 6; 15:53:51 winners 1238+1240 back as two solos (no team), losers 1234 at 15:54:39 and 1236 at
        // 15:54:48. ff9ec8b teamed the winners vs CPU at 15:54:03 (they stuck after its result 15:57:02).
        var log = new List<string>();
        var mm = NewAnyDuo(log);
        mm.PlaceCpuPartnerTeams = true;
        mm.SoloPairReturnWaitSeconds = 270;                                          // irrelevant while SoloPair is off
        var (m0, m1) = PlayOneRoom(mm);
        mm.Entry(Entry(m0.Item1, apply: 2), 300);
        mm.Entry(Entry(m1.Item1, apply: 2), 300);
        Assert.Null(mm.Check(m0.Item1, 313).Room);
        Assert.Null(mm.Check(m1.Item1, 345).Room);                                  // held, no CPU room
        mm.Entry(Entry(m0.Item2, apply: 2), 348);
        mm.Entry(Entry(m1.Item2, apply: 2), 357);
        var room = mm.Check(m1.Item2, 357).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.DoesNotContain(log, l => l.Contains("humans-vs-cpu"));
    }

    [Fact]
    public void SoloPairOff_a_continued_duo_still_gets_its_cpu_room_and_the_solos_then_hold()
    {
        var log = new List<string>();
        var mm = NewAnyDuo(log);
        var (win, lose) = PlayOneRoom(mm);
        mm.Entry(Entry(win.Item1, win.Item2, apply: 2), 200);
        AssertTeamVsTwoStandIns(mm.Check(win.Item1, 212).Room!, win.Item1, win.Item2);
        mm.Entry(Entry(lose.Item1, apply: 2), 233);
        mm.Entry(Entry(lose.Item2, apply: 2), 233);
        Assert.Null(mm.Check(lose.Item1, 380).Room);
        Assert.Equal(ErrorCode.Success, mm.Check(lose.Item1, 380).Code);
        mm.Entry(Entry(win.Item1, apply: 3), 390);                                  // CPU room lost -> back as solos
        mm.Entry(Entry(win.Item2, apply: 3), 391);
        Assert.Equal(4, mm.Check(win.Item2, 391).Room!.Humans);
    }

    [Fact]
    public void SoloPairRegroup_winners_back_as_two_solos_wait_for_the_losers_of_their_4_human_room()
    {
        // 15:53:51 PT: room 6 winners 1238+1240 back as two solos; ff9ec8b teamed them vs CPU at 15:54:03, the losers
        // (15:54:39/48) then waited ~4 min. With the guard they wait and all four meet.
        var log = new List<string>();
        var mm = NewSoloPair(log);
        mm.SoloPairReturnWaitSeconds = 270;
        mm.SoloPairRegroupSeconds = 75;
        var (m0, m1) = PlayOneRoom(mm);
        mm.Entry(Entry(m0.Item1, apply: 2), 300);
        mm.Entry(Entry(m1.Item1, apply: 2), 300);
        Assert.Null(mm.Check(m0.Item1, 313).Room);
        Assert.Null(mm.Check(m1.Item1, 345).Room);
        Assert.Contains(log, l => l.Contains("to come back (up to 75s)"));
        mm.Entry(Entry(m0.Item2, apply: 2), 348);
        mm.Entry(Entry(m1.Item2, apply: 2), 357);
        var room = mm.Check(m1.Item2, 357).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.DoesNotContain(log, l => l.Contains("humans-vs-cpu"));
    }

    [Fact]
    public void SoloPairRegroup_nobody_comes_back_so_the_two_solos_get_their_cpu_room_at_75s()
    {
        var mm = NewSoloPair();
        mm.SoloPairRegroupSeconds = 75;
        var (m0, m1) = PlayOneRoom(mm);
        mm.Entry(Entry(m0.Item1, apply: 2), 300);
        mm.Entry(Entry(m1.Item1, apply: 2), 301);
        Assert.Null(mm.Check(m0.Item1, 374.9).Room);
        var room = mm.Check(m0.Item1, 375).Room;
        Assert.NotNull(room);
        AssertTeamVsTwoStandIns(room!, m0.Item1, m1.Item1);
    }

    [Fact]
    public void SoloPairRegroup_two_fresh_solos_with_no_recent_room_are_not_delayed()
    {
        var mm = NewSoloPair();
        mm.SoloPairRegroupSeconds = 75;
        uint a = _node += 2, b = _node += 2;
        mm.Entry(Entry(a), 0);
        mm.Entry(Entry(b), 0);
        var room = mm.Check(a, 12).Room;
        Assert.NotNull(room);
        AssertTeamVsTwoStandIns(room!, a, b);
    }

    [Theory]
    [InlineData("AnyDuo", Matchmaker.ContinuePairScopeKind.AnyDuo)]
    [InlineData("", Matchmaker.ContinuePairScopeKind.AnyDuo)]
    [InlineData(null, Matchmaker.ContinuePairScopeKind.AnyDuo)]
    [InlineData(" teammates ", Matchmaker.ContinuePairScopeKind.Teammates)]
    public void ParseScope(string? s, Matchmaker.ContinuePairScopeKind want) => Assert.Equal(want, Matchmaker.ParseContinuePairScope(s));

    [Theory]
    [InlineData("Cancel", Matchmaker.ContinuePairPolicy.Cancel)]
    [InlineData(" vscpu ", Matchmaker.ContinuePairPolicy.VsCpu)]
    [InlineData("VS-CPU", Matchmaker.ContinuePairPolicy.VsCpu)]
    [InlineData("off", Matchmaker.ContinuePairPolicy.Off)]
    [InlineData("", Matchmaker.ContinuePairPolicy.Off)]
    [InlineData(null, Matchmaker.ContinuePairPolicy.Off)]
    public void ParseMode(string? s, Matchmaker.ContinuePairPolicy want) => Assert.Equal(want, Matchmaker.ParseContinuePairMode(s));
}
