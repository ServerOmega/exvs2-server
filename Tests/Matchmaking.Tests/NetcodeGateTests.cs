using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-06 netcode active] A card whose cab runs a modified exe (exeOk false) or has no netcode (netActive false) is never
// queued or matched. Not reported (null, an older Client) plays as before unless RequireNetcodeActive is on. Fake entries only.
public class NetcodeGateTests
{
    private const uint OneOnOne = 20, Mix = 23, ClassSolo = 13;
    private const string Key = "aabbccddeeff00112233445566778899aabbccddeeff00112233445566778899";

    private static readonly NetcodeStatus Good = new(Key, true, true);
    private static readonly NetcodeStatus BadExe = new(Key, false, true);
    private static readonly NetcodeStatus NetOff = new(Key, true, false);
    private static readonly NetcodeStatus Unknown = new(null, null, null);
    // [2026-12-10 file checks] a cab whose hook DLL / bngrw.dll fails, and a cab whose Client reports every check true
    private static readonly NetcodeStatus BadHook = new(Key, true, true, HookOk: false, ReaderOk: true);
    private static readonly NetcodeStatus BadReader = new(Key, true, true, HookOk: true, ReaderOk: false);
    private static readonly NetcodeStatus GoodAll = new(Key, true, true, HookOk: true, ReaderOk: true);

    private uint _node = 9500;

    private static Client Cl(uint node)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"P{node}", LocId = $"L{node}", PrefCode = 13,
            GlobalIpaddress = "203.0.113.7", NatMappingType = NatMappingType.NmEndpointIndependent,
            NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private Request.EntryMatching Entry(uint world, uint am, uint? partnerAm = null, long attr2 = 0)
    {
        var me = ++_node;
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(me), MatchingTimeout = 600,
            Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = attr2 });
        if (partnerAm is uint p)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(++_node), Player = new Player { BanapassportAmId = p } });
        return e;
    }

    private static Matchmaker New(Dictionary<uint, NetcodeStatus?> status, bool strict = false, List<string>? log = null, bool strictFiles = false) =>
        new(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, NoCpuPartner = true, Log = log == null ? null : log.Add,
            NetcodeStatusOf = am => status.TryGetValue(am, out var v) ? v : null,
            RequireNetcodeActive = strict, RequireFileChecks = strictFiles,
        };

    // ---------------- rules ----------------

    [Theory]
    [InlineData(true, true, false, NetcodeRefusal.None)]
    [InlineData(false, true, false, NetcodeRefusal.ExeNotOriginal)]
    [InlineData(true, false, false, NetcodeRefusal.NetcodeOff)]
    [InlineData(false, false, false, NetcodeRefusal.ExeNotOriginal)]
    [InlineData(null, true, false, NetcodeRefusal.None)]
    [InlineData(true, null, false, NetcodeRefusal.None)]
    [InlineData(null, null, false, NetcodeRefusal.None)]
    [InlineData(true, true, true, NetcodeRefusal.None)]
    [InlineData(false, true, true, NetcodeRefusal.ExeNotOriginal)]
    [InlineData(true, false, true, NetcodeRefusal.NetcodeOff)]
    [InlineData(null, true, true, NetcodeRefusal.NotReported)]
    [InlineData(true, null, true, NetcodeRefusal.NotReported)]
    [InlineData(null, null, true, NetcodeRefusal.NotReported)]
    public void VerdictFollowsTheRules(bool? exe, bool? net, bool strict, NetcodeRefusal expect) =>
        Assert.Equal(expect, NetcodeGate.Verdict(new NetcodeStatus(Key, exe, net), strict));

    [Fact]
    public void NoPresenceIsOnlyRefusedInStrictMode()
    {
        Assert.Equal(NetcodeRefusal.None, NetcodeGate.Verdict(null, false));
        Assert.Equal(NetcodeRefusal.NotReported, NetcodeGate.Verdict(null, true));
    }

    [Fact]
    public void ReasonCodesAndLinesArePlainAndSafe()
    {
        Assert.Equal("exe_not_original", NetcodeGate.Code(NetcodeRefusal.ExeNotOriginal));
        Assert.Equal("netcode_off", NetcodeGate.Code(NetcodeRefusal.NetcodeOff));
        Assert.Equal("not_reported", NetcodeGate.Code(NetcodeRefusal.NotReported));
        Assert.Equal("ok", NetcodeGate.Code(NetcodeRefusal.None));
        foreach (var r in new[] { NetcodeRefusal.ExeNotOriginal, NetcodeRefusal.NetcodeOff, NetcodeRefusal.NotReported })
        {
            var m = NetcodeGate.Message(r);
            Assert.False(string.IsNullOrWhiteSpace(m));
            Assert.DoesNotContain("\n", m);
        }
        Assert.Equal("", NetcodeGate.Message(NetcodeRefusal.None));
    }

    [Fact]
    public void WorstTeamMemberWins()
    {
        Assert.Equal(NetcodeRefusal.None, NetcodeGate.Worst(Array.Empty<NetcodeRefusal>()));
        Assert.Equal(NetcodeRefusal.ExeNotOriginal, NetcodeGate.Worst(new[] { NetcodeRefusal.None, NetcodeRefusal.NetcodeOff, NetcodeRefusal.ExeNotOriginal }));
        Assert.Equal(NetcodeRefusal.NotReported, NetcodeGate.Worst(new[] { NetcodeRefusal.None, NetcodeRefusal.NotReported }));
    }

    [Theory]
    [InlineData("aabbccddeeff00112233445566778899aabbccddeeff00112233445566778899", true)]
    [InlineData("AABBCCDDEEFF00112233445566778899AABBCCDDEEFF00112233445566778899", false)]
    [InlineData("aabbccdd", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("zzbbccddeeff00112233445566778899aabbccddeeff00112233445566778899", false)]
    public void ExeKeyMustBeOneLowerCaseSha256(string? v, bool ok) => Assert.Equal(ok ? v : null, NetcodeGate.CleanKey(v));

    // ---------------- entry ----------------

    [Fact]
    public void GoodCardsQueueAndMatchAsBefore()
    {
        var mm = New(new() { [1] = Good, [2] = Good });
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 2);
        Assert.Equal(ErrorCode.Success, mm.Entry(a, 0));
        Assert.Equal(ErrorCode.Success, mm.Entry(b, 1));
        Assert.NotNull(mm.Check(a.Myclient.NodeId, 2).Room);
        Assert.Equal(0, mm.NetcodeGateRefusals);
    }

    [Fact]
    public void ModifiedExeIsRefusedAtEntry()
    {
        var log = new List<string>();
        var mm = New(new() { [1] = BadExe }, log: log);
        var a = Entry(OneOnOne, 1);
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(a, 0));
        Assert.Equal(0, mm.QueueLength);
        Assert.Equal(1, mm.NetcodeGateRefusals);
        Assert.Contains(log, l => l.StartsWith("netcode-check:") && l.Contains($"node={a.Myclient.NodeId}") && l.Contains("exe_not_original"));
    }

    [Fact]
    public void NetcodeOffIsRefusedAtEntry()
    {
        var mm = New(new() { [1] = NetOff });
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(Entry(OneOnOne, 1), 0));
        Assert.Equal(0, mm.QueueLength);
    }

    [Fact]
    public void RefusedCardNeverPairsWithAGoodOne()
    {
        var mm = New(new() { [1] = BadExe, [2] = Good });
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 2);
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(a, 0));
        Assert.Equal(ErrorCode.Success, mm.Entry(b, 1));
        for (var t = 2; t < 30; t += 3) Assert.Null(mm.Check(b.Myclient.NodeId, t).Room);
    }

    [Fact]
    public void NotReportedPlaysAsBeforeWhenStrictIsOff()
    {
        var mm = New(new() { [1] = Unknown });                     // an older Client: no values at all
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(OneOnOne, 1), 0));
        var mm2 = New(new());                                       // no presence at all
        Assert.Equal(ErrorCode.Success, mm2.Entry(Entry(OneOnOne, 2), 0));
        var mm3 = New(new() { [3] = new NetcodeStatus(Key, true, null) });   // exe fine, hook too old to say
        Assert.Equal(ErrorCode.Success, mm3.Entry(Entry(OneOnOne, 3), 0));
    }

    [Fact]
    public void StrictRefusesNotReportedAndAcceptsOnlyBothTrue()
    {
        var log = new List<string>();
        var mm = New(new() { [1] = Unknown, [3] = new NetcodeStatus(Key, true, null), [4] = Good }, strict: true, log: log);
        var a = Entry(OneOnOne, 1);
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(a, 0));
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(Entry(OneOnOne, 2), 0));    // no presence at all
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(Entry(OneOnOne, 3), 0));    // netActive not known
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(OneOnOne, 4), 0));
        Assert.Contains(log, l => l.Contains($"node={a.Myclient.NodeId}") && l.Contains("not_reported"));
    }

    [Fact]
    public void StrictStillRefusesAReportedFalseWithItsOwnReason()
    {
        var mm = New(new() { [1] = BadExe, [2] = NetOff }, strict: true);
        var log = new List<string>();
        mm.Log = log.Add;
        mm.Entry(Entry(OneOnOne, 1), 0); mm.Entry(Entry(OneOnOne, 2), 0);
        Assert.Contains(log, l => l.Contains("exe_not_original"));
        Assert.Contains(log, l => l.Contains("netcode_off"));
    }

    [Fact]
    public void RefusalIsLoggedOncePerCabAndReasonWithoutAddressesOrIds()
    {
        var log = new List<string>();
        var mm = New(new() { [4242] = BadExe }, log: log);
        var a = Entry(OneOnOne, 4242);
        for (var i = 0; i < 5; i++) mm.Entry(a, i);
        Assert.Equal(5, mm.NetcodeGateRefusals);
        var lines = log.Where(l => l.StartsWith("netcode-check:")).ToList();
        Assert.Single(lines);
        Assert.DoesNotContain("203.0.113.7", lines[0]);
        Assert.DoesNotContain("4242", lines[0].Replace($"node={a.Myclient.NodeId}", ""));    // no card id
        Assert.DoesNotContain(Key, lines[0]);
    }

    [Fact]
    public void WithoutAStatusSourceNothingIsChecked()
    {
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1) { StaleAfter = 1e6, NoCpuPartner = true, RequireNetcodeActive = true };
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(OneOnOne, 1), 0));
    }

    // ---------------- teams and the other rules ----------------

    [Fact]
    public void ABadTeammateRefusesTheWholeTeam()
    {
        var mm = New(new() { [1] = Good, [2] = BadExe });
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(Entry(Mix, 1, 2), 0));
        Assert.Equal(0, mm.QueueLength);
        var mm2 = New(new() { [1] = Good, [2] = Good });
        Assert.Equal(ErrorCode.Success, mm2.Entry(Entry(Mix, 1, 2), 0));
    }

    [Fact]
    public void MixMatchStillNeedsFourHumansAndAGoodTeamNeverGetsCpuFill()
    {
        var mm = New(new() { [1] = Good, [2] = Good, [3] = Good, [4] = BadExe, [5] = Good });
        var duo = Entry(Mix, 1, 2); var s3 = Entry(Mix, 3); var s4 = Entry(Mix, 4); var s5 = Entry(Mix, 5);
        Assert.Equal(ErrorCode.Success, mm.Entry(duo, 0));
        Assert.Equal(ErrorCode.Success, mm.Entry(s3, 0));
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(s4, 0));               // refused, so only 3 humans so far
        for (var t = 1; t < 30; t += 3) Assert.Null(mm.Check(duo.Myclient.NodeId, t).Room);   // no 3-human or CPU-filled room
        Assert.Equal(ErrorCode.Success, mm.Entry(s5, 31));
        var r = mm.Check(duo.Myclient.NodeId, 32).Room;
        Assert.NotNull(r);
        Assert.Equal(4, r!.Humans);
    }

    [Fact]
    public void ClassMatchFourGoodSolosMatchAndABadOneIsLeftOut()
    {
        var mm = New(new() { [1] = Good, [2] = Good, [3] = Good, [4] = NetOff, [5] = Good });
        var es = new[] { Entry(ClassSolo, 1, attr2: 2), Entry(ClassSolo, 2, attr2: 2), Entry(ClassSolo, 3, attr2: 2), Entry(ClassSolo, 4, attr2: 2) };
        mm.Entry(es[0], 0); mm.Entry(es[1], 0); mm.Entry(es[2], 0);
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(es[3], 0));
        for (var t = 1; t < 20; t += 3) Assert.Null(mm.Check(es[0].Myclient.NodeId, t).Room);
        mm.Entry(Entry(ClassSolo, 5, attr2: 2), 21);
        Assert.Equal(4, mm.Check(es[0].Myclient.NodeId, 22).Room!.Humans);
    }

    // ---------------- while searching ----------------

    [Fact]
    public void ASearchStopsWhenTheCabsCheckFailsAndTheOtherPlayerKeepsWaiting()
    {
        var status = new Dictionary<uint, NetcodeStatus?> { [1] = Good, [2] = Good };
        var log = new List<string>();
        var mm = New(status, log: log);
        var a = Entry(OneOnOne, 1);
        Assert.Equal(ErrorCode.Success, mm.Entry(a, 0));
        status[1] = NetOff;                                         // the cab's presence now says netcode off
        var b = Entry(OneOnOne, 2);
        Assert.Equal(ErrorCode.Success, mm.Entry(b, 1));
        Assert.Null(mm.Check(b.Myclient.NodeId, 2).Room);          // never paired with the bad cab
        var r = mm.Check(a.Myclient.NodeId, 3);
        Assert.Equal(ErrorCode.MatchCanceled, r.Code);
        Assert.Null(r.Room);
        Assert.Contains(log, l => l.StartsWith("netcode-check:") && l.Contains("search stopped") && l.Contains("netcode_off"));
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(a, 4)); // and it can't queue again
        Assert.Equal(ErrorCode.Success, mm.Check(b.Myclient.NodeId, 5).Code);
    }

    [Fact]
    public void ARoomAlreadyFormedIsNotTornDownByALaterChange()
    {
        var status = new Dictionary<uint, NetcodeStatus?> { [1] = Good, [2] = Good };
        var mm = New(status);
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 2);
        mm.Entry(a, 0); mm.Entry(b, 1);
        Assert.NotNull(mm.Check(a.Myclient.NodeId, 2).Room);
        status[1] = BadExe;
        Assert.NotNull(mm.Check(b.Myclient.NodeId, 3).Room);       // the partner still gets the room that already exists
    }

    [Fact]
    public void ACardThatFixesItsCabCanQueueAgain()
    {
        var status = new Dictionary<uint, NetcodeStatus?> { [1] = NetOff };
        var mm = New(status);
        var a = Entry(OneOnOne, 1);
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(a, 0));
        status[1] = Good;
        Assert.Equal(ErrorCode.Success, mm.Entry(a, 1));
    }

    // ---------------- presence store ----------------

    [Fact]
    public void PresenceKeepsTheThreeValuesBesideTheFingerprintAndOmittedClearsThem()
    {
        var p = new PlayerPresenceStore();
        p.Upsert(new PresenceReport { PilotId = 9, NetcodeProfile = "n1-aaf61b1ad1ca268f", ExeKey = Key, ExeOk = true, NetActive = false }, 0);
        Assert.Equal(new NetcodeStatus(Key, true, false), p.NetStatusOf(9, 1, 90));
        Assert.Equal("n1-aaf61b1ad1ca268f", p.NetcodeOf(9, 1, 90));
        p.Upsert(new PresenceReport { PilotId = 9, ExeKey = "not-a-hash", ExeOk = false }, 2);
        Assert.Equal(new NetcodeStatus(null, false, null), p.NetStatusOf(9, 3, 90));    // bad key = missing; omitted netActive = unknown
        Assert.Null(p.NetStatusOf(9, 200, 90));                                        // stale presence = no status
        p.Upsert(new PresenceReport { PilotId = 9 }, 300);                              // an older Client
        Assert.Equal(new NetcodeStatus(null, null, null), p.NetStatusOf(9, 301, 90));
        Assert.Null(p.NetStatusOf(0, 301, 90));
        Assert.Null(p.NetStatusOf(77, 301, 90));
    }

    // ---------------- [2026-12-10] hook DLL and bngrw.dll count like the exe ----------------

    [Theory]
    [InlineData(true, true, false, NetcodeRefusal.None)]
    [InlineData(false, true, false, NetcodeRefusal.HookNotApproved)]
    [InlineData(true, false, false, NetcodeRefusal.ReaderNotSupported)]
    [InlineData(false, false, false, NetcodeRefusal.HookNotApproved)]
    [InlineData(null, true, false, NetcodeRefusal.None)]
    [InlineData(true, null, false, NetcodeRefusal.None)]
    [InlineData(null, null, false, NetcodeRefusal.None)]
    [InlineData(true, true, true, NetcodeRefusal.None)]
    [InlineData(false, true, true, NetcodeRefusal.HookNotApproved)]
    [InlineData(true, false, true, NetcodeRefusal.ReaderNotSupported)]
    [InlineData(null, true, true, NetcodeRefusal.NotReported)]
    [InlineData(true, null, true, NetcodeRefusal.NotReported)]
    [InlineData(null, null, true, NetcodeRefusal.NotReported)]
    public void FileChecksFollowTheSameRulesAsTheExe(bool? hook, bool? reader, bool strictFiles, NetcodeRefusal expect) =>
        Assert.Equal(expect, NetcodeGate.Verdict(new NetcodeStatus(Key, true, true, hook, reader), false, strictFiles));

    [Fact]
    public void AModifiedExeStillComesFirstAndNetcodeOffComesAfterTheFiles()
    {
        Assert.Equal(NetcodeRefusal.ExeNotOriginal, NetcodeGate.Verdict(new NetcodeStatus(Key, false, true, false, false), false));
        Assert.Equal(NetcodeRefusal.HookNotApproved, NetcodeGate.Verdict(new NetcodeStatus(Key, true, false, false, false), false));
        Assert.Equal(NetcodeRefusal.ReaderNotSupported, NetcodeGate.Verdict(new NetcodeStatus(Key, true, false, true, false), false));
    }

    [Fact]
    public void FileCheckStrictnessIsSeparateFromNetcodeStrictness()
    {
        // an older Client reports the exe and netcode but no file checks: fine unless RequireFileChecks is on
        var older = new NetcodeStatus(Key, true, true);
        Assert.Equal(NetcodeRefusal.None, NetcodeGate.Verdict(older, true, false));
        Assert.Equal(NetcodeRefusal.NotReported, NetcodeGate.Verdict(older, true, true));
        Assert.Equal(NetcodeRefusal.None, NetcodeGate.Verdict(GoodAll, true, true));
    }

    [Fact]
    public void CodesAndMessagesForTheFileRefusals()
    {
        Assert.Equal("hook_not_approved", NetcodeGate.Code(NetcodeRefusal.HookNotApproved));
        Assert.Equal("reader_not_supported", NetcodeGate.Code(NetcodeRefusal.ReaderNotSupported));
        foreach (var r in new[] { NetcodeRefusal.HookNotApproved, NetcodeRefusal.ReaderNotSupported })
        {
            var m = NetcodeGate.Message(r);
            Assert.NotEmpty(m);
            Assert.DoesNotContain("\n", m);
        }
        Assert.Equal(NetcodeRefusal.HookNotApproved, NetcodeGate.Worst(new[] { NetcodeRefusal.NetcodeOff, NetcodeRefusal.HookNotApproved }));
        Assert.Equal(NetcodeRefusal.ExeNotOriginal, NetcodeGate.Worst(new[] { NetcodeRefusal.ReaderNotSupported, NetcodeRefusal.ExeNotOriginal }));
    }

    [Fact]
    public void ModifiedHookIsRefusedAtEntryLikeAModifiedExe()
    {
        var log = new List<string>();
        var mm = New(new() { [1] = BadHook }, log: log);
        var a = Entry(OneOnOne, 1);
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(a, 0));
        Assert.Equal(0, mm.QueueLength);
        Assert.Contains(log, l => l.StartsWith("netcode-check:") && l.Contains($"node={a.Myclient.NodeId}") && l.Contains("hook_not_approved"));
    }

    [Fact]
    public void UnsupportedBngrwIsRefusedAtEntryLikeAModifiedExe()
    {
        var log = new List<string>();
        var mm = New(new() { [1] = BadReader }, log: log);
        var a = Entry(OneOnOne, 1);
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(a, 0));
        Assert.Equal(0, mm.QueueLength);
        Assert.Contains(log, l => l.StartsWith("netcode-check:") && l.Contains("reader_not_supported"));
    }

    [Fact]
    public void ABadHookOnOneTeammateRefusesTheWholeTeamAndABadBngrwDoesToo()
    {
        var mm = New(new() { [1] = GoodAll, [2] = BadHook });
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(Entry(Mix, 1, 2), 0));
        var mm2 = New(new() { [1] = GoodAll, [2] = BadReader });
        Assert.Equal(ErrorCode.ErrMatchCondition, mm2.Entry(Entry(Mix, 1, 2), 0));
        var mm3 = New(new() { [1] = GoodAll, [2] = GoodAll });
        Assert.Equal(ErrorCode.Success, mm3.Entry(Entry(Mix, 1, 2), 0));
    }

    [Fact]
    public void ARefusedHookCardNeverPairsWithAGoodOne()
    {
        var mm = New(new() { [1] = BadHook, [2] = GoodAll });
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 2);
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(a, 0));
        Assert.Equal(ErrorCode.Success, mm.Entry(b, 1));
        for (var t = 2; t < 30; t += 3) Assert.Null(mm.Check(b.Myclient.NodeId, t).Room);
    }

    [Fact]
    public void ASearchingCardWhoseFilesTurnBadIsDroppedOnItsNextPoll()
    {
        var status = new Dictionary<uint, NetcodeStatus?> { [1] = GoodAll };
        var log = new List<string>();
        var mm = New(status, log: log);
        var a = Entry(OneOnOne, 1);
        Assert.Equal(ErrorCode.Success, mm.Entry(a, 0));
        status[1] = BadReader;
        var r = mm.Check(a.Myclient.NodeId, 1);
        Assert.Equal(ErrorCode.MatchCanceled, r.Code);
        Assert.Null(r.Room);
        Assert.Contains(log, l => l.StartsWith("netcode-check:") && l.Contains("search stopped") && l.Contains("reader_not_supported"));
    }

    [Fact]
    public void OlderClientsAreNotHeldBackUnlessFileChecksAreRequired()
    {
        Assert.Equal(ErrorCode.Success, New(new() { [1] = new NetcodeStatus(Key, true, true) }).Entry(Entry(OneOnOne, 1), 0));
        Assert.Equal(ErrorCode.ErrMatchCondition, New(new() { [1] = new NetcodeStatus(Key, true, true) }, strictFiles: true).Entry(Entry(OneOnOne, 1), 0));
        Assert.Equal(ErrorCode.Success, New(new() { [1] = GoodAll }, strictFiles: true).Entry(Entry(OneOnOne, 1), 0));
    }

    [Fact]
    public void PresenceKeepsHookOkAndReaderOkAndOmittedClearsThem()
    {
        var p = new PlayerPresenceStore();
        p.Upsert(new PresenceReport { PilotId = 9, ExeKey = Key, ExeOk = true, NetActive = true, HookOk = false, ReaderOk = true }, 0);
        Assert.Equal(new NetcodeStatus(Key, true, true, false, true), p.NetStatusOf(9, 1, 90));
        p.Upsert(new PresenceReport { PilotId = 9, ExeKey = Key, ExeOk = true, NetActive = true }, 2);
        Assert.Equal(new NetcodeStatus(Key, true, true, null, null), p.NetStatusOf(9, 3, 90));
    }
}
