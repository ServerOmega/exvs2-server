using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>
/// [2026-12-12 pair re-entry hold] A cab that left a team room and searches alone with the game's CPU partner is held for a few seconds
/// until its teammate's search arrives, instead of being placed at once with that CPU partner. Fake entries only.
/// </summary>
public class PairReentryHoldTests
{
    private const uint Mix = 23;
    // team: nodes 1001 + 1003 (one search), solos 1011 and 1013 make the first 4-human room
    private const uint A = 1001, B = 1003, C = 1011, D = 1013, E = 1021, F = 1023;

    private static Client Cl(uint node, bool human = true)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = human ? $"P{node}" : Matchmaker.NpcSerial, LocId = $"L{node}", PrefCode = 13,
            GlobalIpaddress = "203.0.113.1", NatMappingType = NatMappingType.NmEndpointIndependent,
            NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = human ? "Y" : "N" });
        return c;
    }

    /// <summary>A search by <paramref name="me"/>: alone, with a human <paramref name="mate"/>, or with the game's CPU partner.</summary>
    private static Request.EntryMatching Entry(uint me, uint apply = 1, uint? mate = null, bool cpu = false)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cl(me), MatchingTimeout = 150, Myplayer = new Player { BanapassportAmId = me },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = Mix }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        if (mate != null)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(mate.Value), Player = new Player { BanapassportAmId = mate.Value } });
        else if (cpu)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(me + 500, false), Player = new Player { BanapassportAmId = 0 } });
        return e;
    }

    private static Matchmaker New(List<string> log, double hold = 6) => new(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1)
    {
        StaleAfter = 1e6, MaxFillWait = 90, InStoreFillAfter = 60, InStoreMaxFillWait = 120,
        NoCpuPartner = true, PlaceCpuPartnerTeams = true, CpuPartnerCancelSeconds = 5,
        Log = log.Add, PairReentryHoldSeconds = hold,
        RegroupFixedPartners = false,   // these tests cover the legacy pair re-entry hold, which applies when fixed regroup is off (on by default since 2026-12-17)
    };

    private static Matchmaker.Room? RoomOf(Matchmaker mm, uint node, double t) => mm.Check(node, t).Room;

    /// <summary>The team A+B and the solos C and D play one room at t=0; A and B are its teammates, E and F then wait as solos.</summary>
    private static void PlayTeamRoom(Matchmaker mm, bool asTeam = true)
    {
        if (asTeam) mm.Entry(Entry(A, mate: B), 0);
        else { mm.Entry(Entry(A), 0); mm.Entry(Entry(B), 0); }
        mm.Entry(Entry(C), 1);
        mm.Entry(Entry(D), 1);
        foreach (var n in new[] { A, C, D }) Assert.NotNull(RoomOf(mm, n, 2));
        if (!asTeam) Assert.NotNull(RoomOf(mm, B, 2));
    }

    private static void SoloWaiters(Matchmaker mm, double t)
    {
        mm.Entry(Entry(E), t);
        mm.Entry(Entry(F), t);
    }

    [Fact]
    public void WithoutTheHold_TheFirstCabIsPlacedAtOnceWithItsCpuPartner()
    {
        var log = new List<string>();
        var mm = New(log, hold: 0);
        PlayTeamRoom(mm);
        SoloWaiters(mm, 90);
        mm.Entry(Entry(A, apply: 2, cpu: true), 100);
        Assert.NotNull(RoomOf(mm, A, 100));   // the old behavior (the bug): a CPU-filled room while the teammate is on its way
        Assert.DoesNotContain(log, l => l.Contains("PAIR-HOLD"));
    }

    [Fact]
    public void FirstCabOfABrokenTeam_IsHeld_NotPlacedWithItsCpuPartner()
    {
        var log = new List<string>();
        var mm = New(log);
        PlayTeamRoom(mm);
        SoloWaiters(mm, 90);
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(A, apply: 2, cpu: true), 100));
        foreach (var t in new[] { 100.0, 102, 104, 105.5 })
        {
            var r = mm.Check(A, t);
            Assert.Equal(ErrorCode.Success, r.Code);   // keeps polling: not cancelled, not dropped
            Assert.Null(r.Room);
        }
        Assert.Single(log, l => l.Contains("PAIR-HOLD node=1001 ") && l.Contains("teammate node=1003"));
        Assert.Equal(1, mm.PairReentryHoldCount);
        // the solos that wait are not touched
        Assert.Null(RoomOf(mm, E, 105.5));
    }

    [Fact]
    public void TeammateArrives_HoldEndsAtOnce_AndTheLogSaysSo()
    {
        var log = new List<string>();
        var mm = New(log);
        PlayTeamRoom(mm);
        SoloWaiters(mm, 90);
        mm.Entry(Entry(A, apply: 2, cpu: true), 100);
        Assert.Null(RoomOf(mm, A, 102));
        mm.Entry(Entry(B, apply: 2, cpu: true), 103);   // the other half of the broken team
        var ra = RoomOf(mm, A, 103.5);
        var rb = RoomOf(mm, B, 103.5);
        Assert.True(ra != null || rb != null);          // matching is as before: nobody waits for the full hold
        Assert.Single(log, l => l.Contains("PAIR-HOLD-END node=1001") && l.Contains("teammate entered"));
        Assert.Equal(0, mm.PairReentryHoldExpiredCount);
        Assert.DoesNotContain(log, l => l.Contains("PAIR-HOLD node=1003"));   // the second cab is never held
    }

    [Fact]
    public void NoTeammate_HoldExpiresAfterTheShortLimit_ThenMatchesAsBefore()
    {
        var log = new List<string>();
        var mm = New(log, hold: 6);
        PlayTeamRoom(mm);
        SoloWaiters(mm, 90);
        mm.Entry(Entry(A, apply: 2, cpu: true), 100);
        Assert.Null(RoomOf(mm, A, 105.9));
        var room = RoomOf(mm, A, 106.1);
        Assert.NotNull(room);                            // the hold is over: a room with its CPU partner as before
        Assert.Single(log, l => l.Contains("PAIR-HOLD-END node=1001") && l.Contains("no teammate within 6s"));
        Assert.Equal(1, mm.PairReentryHoldExpiredCount);
    }

    [Fact]
    public void TeammateAlreadyEntered_FirstCabIsNeverHeld()
    {
        var log = new List<string>();
        var mm = New(log);
        PlayTeamRoom(mm);
        SoloWaiters(mm, 90);
        mm.Entry(Entry(B, apply: 2, cpu: true), 99);    // B is first this time and is held; A then arrives
        Assert.Null(RoomOf(mm, B, 99.5));
        mm.Entry(Entry(A, apply: 2, cpu: true), 100);
        Assert.Equal(1, mm.PairReentryHoldCount);
        Assert.DoesNotContain(log, l => l.Contains("PAIR-HOLD node=1001"));
        Assert.True(RoomOf(mm, A, 100.5) != null || RoomOf(mm, B, 100.5) != null);
    }

    [Fact]
    public void TwoSolosPutOnOneSide_AreNotATeam_NoHold()
    {
        var log = new List<string>();
        var mm = New(log);
        PlayTeamRoom(mm, asTeam: false);                 // A and B entered as two solos: not a paired room
        SoloWaiters(mm, 90);
        mm.Entry(Entry(A, apply: 2, cpu: true), 100);
        Assert.NotNull(RoomOf(mm, A, 100));
        Assert.DoesNotContain(log, l => l.Contains("PAIR-HOLD"));
        Assert.Equal(0, mm.PairReentryHoldCount);
    }

    [Fact]
    public void AllHumanSearches_AreNeverHeld()
    {
        var log = new List<string>();
        var mm = New(log);
        PlayTeamRoom(mm);
        SoloWaiters(mm, 90);
        mm.Entry(Entry(A, apply: 2), 100);               // alone, no CPU partner (a solo search)
        mm.Entry(Entry(B, apply: 2), 100);
        Assert.DoesNotContain(log, l => l.Contains("PAIR-HOLD"));
        Assert.True(RoomOf(mm, A, 100.5) != null || RoomOf(mm, E, 100.5) != null);
    }

    [Fact]
    public void TheTeamReEntersTogether_NoHold_AndNoChangeToMatching()
    {
        var log = new List<string>();
        var mm = New(log);
        PlayTeamRoom(mm);
        SoloWaiters(mm, 90);
        mm.Entry(Entry(A, apply: 2, mate: B), 100);      // the normal case: one search with both nodes
        Assert.NotNull(RoomOf(mm, A, 100));
        Assert.DoesNotContain(log, l => l.Contains("PAIR-HOLD"));
    }

    [Fact]
    public void LongAfterTheRoom_TheMemoryIsNotUsed()
    {
        var log = new List<string>();
        var mm = New(log);
        PlayTeamRoom(mm);
        SoloWaiters(mm, 1990);
        mm.Entry(Entry(A, apply: 2, cpu: true), 2000);   // beyond ContinuePairWindow (900 s)
        Assert.NotNull(RoomOf(mm, A, 2000));
        Assert.DoesNotContain(log, l => l.Contains("PAIR-HOLD"));
    }

    [Fact]
    public void HoldOff_ByDefaultOnTheMatchmaker()
    {
        Assert.Equal(0, new Matchmaker(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1).PairReentryHoldSeconds);
    }
}
