using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// 2026-11-26 ~4:07 and 4:13 PT: a results-screen Team Up pair (class-team entry) sent
// CancelMatching ~25 s into the search. The hook blocked the game's team-leave, but the
// cancel had already reached the matchmaker, which dropped the pair. The hook then held a
// dead loading screen until the 2-minute cap. TeamUpCancelGrace keeps that early cancel
// from dropping the pair, and a re-entry of the same two nodes resumes the same search.
public class TeamUpCancelGraceTests
{
    private uint _node = 24000;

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

    private static Request.EntryMatching Entry(uint leader, uint? member = null, uint apply = 1, uint world = 14)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cl(leader), MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = leader },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        if (member != null)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(member.Value), Player = new Player { BanapassportAmId = member.Value } });
        return e;
    }

    private static Matchmaker NewMm(List<string>? log = null, double grace = 30, double stale = 20)
    {
        return new Matchmaker(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = stale, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3,
            NoCpuPartner = true,
            ContinuePairMode = Matchmaker.ContinuePairPolicy.VsCpu,
            ContinuePairSeconds = 12,
            ContinuePairScope = Matchmaker.ContinuePairScopeKind.AnyDuo,
            CrossWorldTeamRooms = false,
            PairNeverCpu = true,
            PairCpuFallbackSeconds = 0,
            PairSearchLog = true,
            PairCancelQuarantineSeconds = 180,
            TeamUpCancelGraceSeconds = grace,
            Log = log == null ? null : log.Add,
        };
    }

    private (uint A, uint B) Pair()
    {
        uint a = _node += 2, b = _node += 2;
        return (a, b);
    }

    private static void AssertWaiting((ErrorCode Code, Matchmaker.Room? Room, uint ApplyId) r)
    {
        Assert.Equal(ErrorCode.Success, r.Code);
        Assert.Null(r.Room);
    }

    [Fact]
    public void Default_grace_is_30_seconds_and_zero_disables_it()
    {
        Assert.Equal(30, new Matchmaker(3, true, 15, 1).TeamUpCancelGraceSeconds);
        var mm = NewMm(grace: 0);
        Assert.Equal(0, mm.TeamUpCancelGraceSeconds);
        var (a, b) = Pair();
        mm.Entry(Entry(a, b), 0);
        mm.Cancel(a, 26, applyId: 1);
        Assert.Equal(0, mm.QueueLength);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(b, 27).Code);
    }

    [Fact]
    public void An_early_class_team_cancel_keeps_the_pair_queued()
    {
        var log = new List<string>();
        var mm = NewMm(log);
        var (a, b) = Pair();
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(a, b, world: 14), 0));
        AssertWaiting(mm.Check(a, 3));
        mm.Cancel(a, 26.3, applyId: 1);
        Assert.Contains(log, l => l.StartsWith("PAIR-SEARCH cancel-grace") && l.Contains("answer=WAIT") && l.Contains("waited=26.3s"));
        Assert.DoesNotContain(log, l => l.StartsWith("PAIR-SEARCH end") && l.Contains("cancelled by node"));
        Assert.DoesNotContain(log, l => l.StartsWith("QUARANTINE"));
        AssertWaiting(mm.Check(a, 27));
        AssertWaiting(mm.Check(b, 28));
        Assert.Equal(1, mm.QueueLength);
    }

    [Fact]
    public void A_reentry_of_the_same_pair_during_grace_resumes_the_same_search()
    {
        var log = new List<string>();
        var mm = NewMm(log);
        var (a, b) = Pair();
        mm.Entry(Entry(a, b, apply: 2, world: 14), 100);
        mm.Check(a, 103);
        mm.Cancel(a, 126, applyId: 2);                 // 26 s in
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(a, b, apply: 3, world: 14), 140)); // 14 s after cancel
        Assert.Contains(log, l => l.StartsWith("PAIR-SEARCH resume") && l.Contains("apply=3") && l.Contains("was-apply=2") && l.Contains("waited=40s"));
        var r = mm.Check(a, 141);
        AssertWaiting(r);
        Assert.Equal(1, mm.QueueLength);               // same slot, not a second search
        // a stale cancel of the pre-resume apply_id must not end the resumed search
        mm.Cancel(a, 142, applyId: 2);
        AssertWaiting(mm.Check(a, 143));
        // original wait clock: matching timeout is still 150 s from the first entry (100)
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(a, 251).Code);
        Assert.Contains(log, l => l.StartsWith("PAIR-SEARCH end") && l.Contains("matching timeout"));
    }

    [Fact]
    public void After_grace_a_stopped_pair_is_dropped_as_stale()
    {
        var log = new List<string>();
        var mm = NewMm(log, stale: 20);
        var (a, b) = Pair();
        mm.Entry(Entry(a, b), 0);
        mm.Check(a, 3);
        mm.Cancel(a, 26, applyId: 1);                  // grace until 56
        // another cabinet entering during grace must not stale-sweep this pair
        uint s = _node += 2;
        mm.Entry(Entry(s), 50);
        Assert.DoesNotContain(log, l => l.Contains("stopped polling (stale)"));
        AssertWaiting(mm.Check(a, 50));
        // after grace (56) + StaleAfter (20) = 76, a later entry sweeps them
        uint s2 = _node += 2;
        mm.Entry(Entry(s2), 77);
        Assert.Contains(log, l => l.StartsWith("PAIR-SEARCH end") && l.Contains("stopped polling (stale)"));
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(a, 78).Code);
    }

    [Fact]
    public void A_cancel_past_the_window_still_drops_the_pair()
    {
        var log = new List<string>();
        var mm = NewMm(log);
        var (a, b) = Pair();
        mm.Entry(Entry(a, b), 0);
        mm.Check(a, 3);
        mm.Cancel(a, 30, applyId: 1);                  // exactly 30 s: not inside the window
        Assert.Contains(log, l => l.StartsWith("PAIR-SEARCH cancel") && l.Contains("answer=CANCEL"));
        Assert.Contains(log, l => l.StartsWith("PAIR-SEARCH end") && l.Contains("cancelled by node"));
        Assert.Equal(0, mm.QueueLength);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(b, 31).Code);
    }

    [Fact]
    public void A_second_cancel_during_grace_is_still_swallowed()
    {
        var log = new List<string>();
        var mm = NewMm(log);
        var (a, b) = Pair();
        mm.Entry(Entry(a, b), 0);
        mm.Cancel(a, 25, applyId: 1);
        mm.Cancel(a, 28, applyId: 1);
        Assert.Equal(2, log.Count(l => l.StartsWith("PAIR-SEARCH cancel-grace")));
        Assert.DoesNotContain(log, l => l.StartsWith("PAIR-SEARCH end") && l.Contains("cancelled by node"));
        AssertWaiting(mm.Check(a, 29));
    }

    [Fact]
    public void A_solo_cancel_is_not_swallowed()
    {
        var log = new List<string>();
        var mm = NewMm(log);
        uint a = _node += 2;
        mm.Entry(Entry(a), 0);
        mm.Cancel(a, 5, applyId: 1);
        Assert.DoesNotContain(log, l => l.Contains("cancel-grace"));
        Assert.Contains(log, l => l.StartsWith("drop ") && l.Contains("cancelled by node"));
        Assert.Equal(0, mm.QueueLength);
        Assert.Equal(ErrorCode.ErrMatchNoentry, mm.Check(a, 6).Code);
    }

    [Fact]
    public void Two_solos_are_not_placed_with_a_grace_held_pair()
    {
        var mm = NewMm();
        var (a, b) = Pair();
        mm.Entry(Entry(a, b, world: 14), 0);
        mm.Cancel(a, 26, applyId: 1);
        uint s1 = _node += 2, s2 = _node += 2;
        mm.Entry(Entry(s1, world: 13), 27);
        mm.Entry(Entry(s2, world: 13), 28);
        AssertWaiting(mm.Check(a, 29));
        AssertWaiting(mm.Check(s1, 29));
        Assert.True(mm.CrossWorldTeamRooms == false);
    }

    [Fact]
    public void Another_human_team_can_still_match_the_pair_during_grace()
    {
        var mm = NewMm();
        var (a, b) = Pair();
        mm.Entry(Entry(a, b, world: 14), 0);
        mm.Cancel(a, 26, applyId: 1);
        uint c = _node += 2, d = _node += 2;
        mm.Entry(Entry(c, d, world: 14), 27);
        var room = mm.Check(a, 28).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.DoesNotContain(room.Clients, x => !Matchmaker.Unit.IsHuman(x.Client));
    }

    [Fact]
    public void Matching_timeout_still_ends_a_grace_held_pair()
    {
        var log = new List<string>();
        var mm = NewMm(log, stale: 1e6);
        var (a, b) = Pair();
        mm.Entry(Entry(a, b), 0);
        mm.Cancel(a, 26, applyId: 1);
        AssertWaiting(mm.Check(a, 149));
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(a, 151).Code);
        Assert.Contains(log, l => l.StartsWith("PAIR-SEARCH end") && l.Contains("matching timeout"));
    }

    [Fact]
    public void A_solo_reentry_of_one_cabinet_ends_the_pair_search()
    {
        var log = new List<string>();
        var mm = NewMm(log);
        var (a, b) = Pair();
        mm.Entry(Entry(a, b, apply: 2), 0);
        mm.Cancel(a, 26, applyId: 2);
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(a, apply: 3), 40)); // leader comes back alone
        Assert.Contains(log, l => l.Contains("replaced by re-entry") || l.Contains("same cabinet entered again"));
        AssertWaiting(mm.Check(a, 41));   // the solo is searching
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(b, 41).Code); // partner is told the pair search ended
    }

    [Fact]
    public void CrossWorldTeamRooms_stays_off_by_default()
    {
        Assert.False(new Matchmaker(3, true, 15, 1).CrossWorldTeamRooms);
        Assert.False(NewMm().CrossWorldTeamRooms);
    }
}
