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
