using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

public sealed class FixedRegroupTests
{
    private static Request.EntryMatching Entry(uint node, uint partner = 0, bool cpu = false, uint apply = 1, uint world = 7)
    {
        var e = new Request.EntryMatching
        {
            Myclient = FedWorld.Cl(node), Myplayer = new Player { BanapassportAmId = node + 100000 },
            ApplyId = apply, MatchingTimeout = 150,
            World = new World { MuchaGameId = "synthetic", Version = 1, WorldId = world },
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = world == 7 ? 900 : 0 });
        if (partner != 0 || cpu)
        {
            var client = FedWorld.Cl(cpu ? node + 1 : partner);
            if (cpu) { client.PcbSerial = Matchmaker.NpcSerial; client.Properties[0].PropertyValue = "N"; }
            e.Groups.Add(new Request.EntryMatching.Group { Client = client,
                Player = new Player { BanapassportAmId = cpu ? 0u : partner + 100000 } });
        }
        return e;
    }

    private sealed class Scenario
    {
        public Matchmaker Mm { get; }
        public Matchmaker.Room Original { get; }
        public List<string> Log { get; } = new();
        public Scenario(bool enabled = true, bool fixedTeam = true)
        {
            Mm = new Matchmaker(allowPartial: false, softWait: 0, seed: 1)
            {
                StaleAfter = 1000, RoomEndLog = true, RegroupFixedPartners = enabled,
                FixedRegroupWindowSeconds = 20, FixedRegroupHoldSeconds = 6, PairReentryHoldSeconds = 6,
                NoCpuPartner = true, CpuPartnerCancelSeconds = 5, MinimizeHumanWait = true,
                CardIn = (_, _) => true, Log = Log.Add,
            };
            if (fixedTeam) Mm.Entry(Entry(10, 20), 100);
            else { Mm.Entry(Entry(10), 100); Mm.Entry(Entry(20), 100); }
            Mm.Entry(Entry(30, 40), 100);
            Original = Assert.IsType<Matchmaker.Room>(Mm.Check(10, 101).Room);
            Mm.Check(20, 101); Mm.Check(30, 101);
            Mm.Check(999, 300); // Let the legacy retained units expire without calling EntryMatching.
        }
        public void Opponents(double now) => Mm.Entry(Entry(50, 60), now);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void ExactFixedPartnersReformAndEachGetsItsOwnApplyCounter(bool firstCpu, bool secondCpu)
    {
        var s = new Scenario();
        s.Opponents(300);
        Assert.Equal(ErrorCode.Success, s.Mm.Entry(Entry(10, cpu: firstCpu, apply: 11), 301));
        Assert.Null(s.Mm.Check(10, 302).Room);
        Assert.Equal(ErrorCode.Success, s.Mm.Entry(Entry(20, cpu: secondCpu, apply: 27), 304));
        var a = s.Mm.Check(10, 304);
        var b = s.Mm.Check(20, 304);
        Assert.NotNull(a.Room);
        Assert.Equal(a.Room!.RoomId, b.Room!.RoomId);
        Assert.Equal(11u, a.ApplyId); Assert.Equal(27u, b.ApplyId);
        Assert.Equal(4, a.Room.Humans);
        Assert.All(a.Room.Clients, rc => Assert.True(Matchmaker.Unit.IsHuman(rc.Client)));
        var side = a.Room.Clients.Single(rc => rc.Client.NodeId == 10).GroupId;
        Assert.Equal(side, a.Room.Clients.Single(rc => rc.Client.NodeId == 20).GroupId);
        Assert.NotEqual(side, a.Room.Clients.Single(rc => rc.Client.NodeId == 50).GroupId);
        Assert.Equal(ErrorCode.Success, s.Mm.Entry(Entry(20, cpu: secondCpu, apply: 27), 305));
        Assert.Equal(a.Room.RoomId, s.Mm.Check(20, 305).Room!.RoomId);
        Assert.Contains(s.Log, l => l.StartsWith("fixed-regroup: reunited"));
    }

    [Fact]
    public void FirstCpuEntrySurvivesItsNormalFiveSecondCancelOnlyForTheBoundedHold()
    {
        var s = new Scenario();
        s.Mm.Entry(Entry(10, cpu: true, apply: 2), 301);
        Assert.Equal(ErrorCode.Success, s.Mm.Check(10, 306.5).Code);
        Assert.Equal(ErrorCode.MatchCanceled, s.Mm.Check(10, 307.1).Code);
        s.Mm.Entry(Entry(10, cpu: true, apply: 3), 309);
        Assert.Equal(ErrorCode.MatchCanceled, s.Mm.Check(10, 314.1).Code); // Retry cannot renew the first-entry hold.
    }

    [Fact]
    public void SplitEntryIsNotTrappedInTheOriginalStillLoadingRoom()
    {
        var mm = new Matchmaker(allowPartial: false)
        {
            RegroupFixedPartners = true, MinimizeHumanWait = true, StaleAfter = 1000, NoCpuPartner = true,
        };
        mm.Entry(Entry(10, 20), 100); mm.Entry(Entry(30, 40), 100);
        var old = mm.Check(10, 101).Room!;
        mm.Check(30, 101);
        mm.Entry(Entry(10, cpu: true, apply: 11), 103);
        Assert.Null(mm.Check(10, 103).Room);
        mm.Entry(Entry(20, cpu: true, apply: 27), 104);
        mm.Entry(Entry(50, 60), 104);
        var repaired = Assert.IsType<Matchmaker.Room>(mm.Check(20, 104).Room);
        Assert.NotEqual(old.RoomId, repaired.RoomId);
        Assert.Equal(27u, mm.Check(20, 104).ApplyId);
    }

    [Fact]
    public void RefusedCabinetImpersonationCannotConsumeTheLegitimateRegroupOpportunity()
    {
        var s = new Scenario();
        s.Mm.Entry(Entry(10, cpu: true, apply: 11), 301);
        var forged = Entry(10, cpu: true, apply: 12);
        forged.Myclient.PcbSerial = "other-cabinet";
        Assert.Equal(ErrorCode.ErrDuplicateEntry, s.Mm.Entry(forged, 302));
        s.Mm.Entry(Entry(20, cpu: true, apply: 27), 303);
        s.Opponents(304);
        Assert.NotNull(s.Mm.Check(10, 304).Room);
    }

    [Fact]
    public void RememberedPairCannotBypassLoadingProtectionForADifferentRoom()
    {
        var s = new Scenario();
        s.Mm.Entry(Entry(10, apply: 2), 301);
        s.Mm.Entry(Entry(70), 302);
        s.Opponents(308); // Original partner absent; the bounded hold has yielded to an ordinary room.
        var newer = Assert.IsType<Matchmaker.Room>(s.Mm.Check(10, 308).Room);
        Assert.NotEqual(s.Original.RoomId, newer.RoomId);
        s.Mm.Entry(Entry(10, cpu: true, apply: 3), 309);
        Assert.Equal(newer.RoomId, s.Mm.Check(10, 309).Room!.RoomId);
        Assert.DoesNotContain(s.Log, l => l.StartsWith("fixed-regroup: reunited"));
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("used")]
    public void UnusableRegroupChanceFallsBackToLegacyFirstCabHold(string state)
    {
        var s = new Scenario();
        s.Mm.PlaceCpuPartnerTeams = true;
        s.Mm.Entry(Entry(10, cpu: true, apply: 2), 301);
        double retryAt;
        if (state == "canceled")
        {
            s.Mm.Cancel(10, 302, applyId: 2);
            retryAt = 303;
        }
        else if (state == "expired")
        {
            s.Mm.Check(999, 322);
            retryAt = 323;
        }
        else
        {
            s.Mm.Entry(Entry(20, cpu: true, apply: 3), 302);
            s.Opponents(303);
            Assert.NotNull(s.Mm.Check(10, 303).Room);
            s.Mm.Check(20, 303);
            s.Mm.Check(999, 400);
            retryAt = 401;
        }
        s.Mm.Entry(Entry(10, cpu: true, apply: 11), retryAt);
        s.Mm.Entry(Entry(80), retryAt + 1);
        s.Mm.Entry(Entry(90), retryAt + 1);
        Assert.Null(s.Mm.Check(10, retryAt + 2).Room); // Legacy hold survives a remembered but unusable regroup.
        Assert.NotNull(s.Mm.Check(10, retryAt + 6.1).Room);
    }

    [Fact]
    public void AnotherCabRegistrationOnSharedPublicIpDoesNotCancelFixedPartners()
    {
        var s = new Scenario();
        s.Mm.Entry(Entry(10, cpu: true, apply: 11), 301);
        s.Mm.RegisterIssued(new uint[] { 70, 71 }, "203.0.113.20", 302);
        s.Mm.Entry(Entry(20, cpu: true, apply: 27), 303);
        s.Opponents(304);
        Assert.NotNull(s.Mm.Check(10, 304).Room);
        Assert.Contains(s.Log, l => l.StartsWith("fixed-regroup: reunited"));
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("mode")]
    [InlineData("partner")]
    [InlineData("node")]
    [InlineData("pilot")]
    [InlineData("source")]
    [InlineData("late")]
    [InlineData("card-out")]
    [InlineData("registration")]
    public void ExplicitIntentIdentityAndExpiryPreventReconstruction(string reason)
    {
        var s = new Scenario();
        s.Mm.Entry(Entry(10, cpu: true, apply: 2), 301);
        if (reason == "cancel") s.Mm.Cancel(10, 302, applyId: 2);
        var second = Entry(20, cpu: true, apply: 3);
        if (reason == "mode") second.World.WorldId = 14;
        if (reason == "partner") second = Entry(20, 70, apply: 3);
        if (reason == "node") second.Myclient.NodeId = 22;
        if (reason == "pilot") second.Myplayer.BanapassportAmId = 999;
        if (reason == "source") second.Myclient.GlobalIpaddress = "198.51.100.70";
        if (reason == "card-out") s.Mm.CardIn = (_, _) => false;
        if (reason == "registration") s.Mm.RegisterIssued(new uint[] { 20, 21 }, "203.0.113.20", 302);
        s.Mm.Entry(second, reason == "late" ? 322 : 303);
        Assert.DoesNotContain(s.Log, l => l.StartsWith("fixed-regroup: reunited"));
    }

    [Fact]
    public void LastRoomsRandomSidesDoNotOverrideAnExplicitNewHumanPartner()
    {
        var s = new Scenario();
        s.Mm.Entry(Entry(10, cpu: true, apply: 2), 301);
        s.Mm.Entry(Entry(20, 70, apply: 3), 302);
        s.Mm.Entry(Entry(50, 60), 303);
        Assert.DoesNotContain(s.Log, l => l.StartsWith("fixed-regroup: reunited"));
        var room = s.Mm.Check(20, 303).Room;
        if (room != null)
            Assert.Equal(room.Clients.Single(x => x.Client.NodeId == 20).GroupId,
                room.Clients.Single(x => x.Client.NodeId == 70).GroupId);
    }

    [Theory]
    [InlineData("netcode")]
    [InlineData("hook")]
    [InlineData("blocked")]
    [InlineData("stale")]
    public void RegroupDoesNotBypassFreshnessOrPlayerCompatibility(string guard)
    {
        var s = new Scenario();
        s.Mm.Entry(Entry(10, cpu: true, apply: 2), 301);
        var b = Entry(20, cpu: true, apply: 3);
        if (guard == "netcode") s.Mm.NetcodeStatusOf = _ => new NetcodeStatus { ExeOk = false };
        if (guard == "hook")
        {
            s.Mm.HookLockEnabled = true;
            s.Mm.HookKeyOf = am => new string(am == 100010 ? 'a' : 'b', 64);
        }
        if (guard == "blocked") b.BlBanapassportAmIds = new uint[] { 100010 };
        if (guard == "stale") s.Mm.StaleAfter = 1;
        s.Mm.Entry(b, 304);
        Assert.DoesNotContain(s.Log, l => l.StartsWith("fixed-regroup: reunited"));
    }

    [Fact]
    public void RandomlyAssignedShuffleTeammatesHaveNoFixedEntryLineage()
    {
        var mm = new Matchmaker(allowPartial: false) { RegroupFixedPartners = true, StaleAfter = 1000, NoCpuPartner = true };
        foreach (var n in new uint[] { 10, 20, 30, 40 }) mm.Entry(Entry(n, world: 23), 100);
        var room = mm.Check(10, 101).Room!;
        var sameSide = room.Clients.GroupBy(rc => rc.GroupId).First().Select(rc => rc.Client.NodeId).ToArray();
        mm.Check(999, 300);
        foreach (var n in sameSide) mm.Entry(Entry(n, cpu: true, apply: 2, world: 23), 301);
        Assert.Equal(2, mm.QueueLength);
    }

    [Fact]
    public void DisabledFeatureRetainsOriginalCpuEntries()
    {
        var s = new Scenario(enabled: false);
        s.Mm.Entry(Entry(10, cpu: true, apply: 2), 301);
        s.Mm.Entry(Entry(20, cpu: true, apply: 2), 302);
        Assert.DoesNotContain(s.Log, l => l.StartsWith("fixed-regroup: reunited"));
        Assert.Equal(2, s.Mm.QueueLength);
    }

    [Fact]
    public void MissingPartnerHoldYieldsToNormalMatchingAndCannotStretchBeyondTenSeconds()
    {
        var s = new Scenario();
        s.Mm.FixedRegroupHoldSeconds = 1000;
        s.Mm.Entry(Entry(10, apply: 2), 301);
        s.Mm.Entry(Entry(70), 302);
        s.Opponents(303);
        Assert.Null(s.Mm.Check(10, 310.9).Room);
        Assert.NotNull(s.Mm.Check(10, 311.1).Room);
    }

    [Fact]
    public void FailedReconstructedRoomDoesNotStartAnotherRegroupCycle()
    {
        var s = new Scenario();
        s.Opponents(300);
        s.Mm.Entry(Entry(10, cpu: true, apply: 2), 301);
        s.Mm.Entry(Entry(20, cpu: true, apply: 3), 302);
        Assert.NotNull(s.Mm.Check(10, 303).Room);
        Assert.NotNull(s.Mm.Check(20, 303).Room);
        s.Mm.Entry(Entry(10, cpu: true, apply: 4), 340);
        s.Mm.Entry(Entry(20, cpu: true, apply: 5), 341);
        Assert.Single(s.Log, l => l.StartsWith("fixed-regroup: reunited"));
    }

    [Fact]
    public void AcceptedCancelOfReconstructedUnitHonorsEachCallersApplyCounter()
    {
        var s = new Scenario();
        s.Mm.Entry(Entry(10, cpu: true, apply: 11), 301);
        s.Mm.Entry(Entry(20, cpu: true, apply: 27), 302);
        s.Mm.Cancel(20, 303, applyId: 26);
        Assert.Equal(1, s.Mm.QueueLength);
        s.Mm.Cancel(20, 304, applyId: 27);
        Assert.Equal(0, s.Mm.QueueLength);
        Assert.Null(s.Mm.Check(10, 305).Room);
    }

    [Fact]
    public async Task RemoteHostedOriginalTeamRegroupsOnItsHomeAndCommitsAsATeamAcrossFederation()
    {
        var w = new FedWorld();
        void Tweak(Matchmaker mm)
        {
            mm.RegroupFixedPartners = true; mm.FixedRegroupHoldSeconds = 6;
            mm.FixedRegroupWindowSeconds = 20; mm.NoCpuPartner = true;
            mm.PairPracticeSearch = true; mm.MinimizeHumanWait = true;
        }
        var la = w.Add("la", 101, crossAfter: 0, mmTweak: Tweak);
        var va = w.Add("va", 202, crossAfter: 0, mmTweak: Tweak);
        w.Start();
        var teamHome = string.CompareOrdinal(la.Key.ServerId, va.Key.ServerId) > 0 ? la : va;
        var opponentHome = teamHome == la ? va : la; // Lower ID hosts, so the prior room really is remote.
        var a = w.Enter(teamHome, 14, team: true);
        var opponents = w.Enter(opponentHome, 14, team: true);
        await w.Pump(5);
        Assert.NotNull(w.Room(teamHome, a.Node));
        Assert.NotNull(w.Room(opponentHome, opponents.Node));
        w.Offset += 200;
        teamHome.Mm.Check(999, w.Now()); opponentHome.Mm.Check(999, w.Now());
        var originalPartner = a.E.Groups[0];
        Request.EntryMatching Reentry(bool member)
        {
            var e = ProtoBuf.Serializer.DeepClone(a.E);
            e.Groups.Clear(); e.ApplyId = member ? 27u : 11u;
            if (member) { e.Myclient = ProtoBuf.Serializer.DeepClone(originalPartner.Client); e.Myplayer = ProtoBuf.Serializer.DeepClone(originalPartner.Player); }
            var cpu = FedWorld.Cl(e.Myclient.NodeId + 10000);
            cpu.Properties[0].PropertyValue = "N"; cpu.PcbSerial = Matchmaker.NpcSerial;
            e.Groups.Add(new Request.EntryMatching.Group { Client = cpu, Player = new Player() });
            return e;
        }
        Assert.Equal(ErrorCode.Success, teamHome.Mm.Entry(Reentry(false), w.Now()));
        w.Offset += 2;
        Assert.Equal(ErrorCode.Success, teamHome.Mm.Entry(Reentry(true), w.Now()));
        var ticket = Assert.Single(teamHome.Mm.ExportTickets(w.Now()));
        using (var stream = new MemoryStream(ticket.Entry))
        {
            var restored = ProtoBuf.Serializer.Deserialize<Request.EntryMatching>(stream);
            Assert.Equal(originalPartner.Client.NodeId, Assert.Single(restored.Groups).Client.NodeId);
            Assert.True(Matchmaker.Unit.IsHuman(restored.Groups[0].Client));
        }
        w.Enter(opponentHome, 14, team: true);
        await w.Pump(5);
        var first = teamHome.Mm.Check(a.Node, w.Now());
        var second = teamHome.Mm.Check(originalPartner.Client.NodeId, w.Now());
        Assert.NotNull(first.Room);
        Assert.Equal(first.Room!.RoomId, second.Room!.RoomId);
        Assert.Equal(11u, first.ApplyId); Assert.Equal(27u, second.ApplyId);
        Assert.Equal(first.Room.Clients.Single(c => c.Client.NodeId == a.Node).GroupId,
            first.Room.Clients.Single(c => c.Client.NodeId == originalPartner.Client.NodeId).GroupId);
    }
}
