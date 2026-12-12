using System.Text.Json;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;
using ResultSave = nue.protocol.exvs.Request.SaveVsmOnResult;

namespace Matchmaking.Tests;

public sealed class PairDiagnosticsTests
{
    private static Client Cab(uint node, string serial, string ip = "192.0.2.10") => new()
    {
        NodeId = node, PcbSerial = serial, GlobalIpaddress = ip,
        Properties = { new Client.Property { PropertyId = 0, PropertyValue = "Y" } },
    };

    private static Request.EntryMatching Entry(uint leader, uint partner = 0, uint apply = 1,
        string? serial = null, string ip = "192.0.2.10")
    {
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cab(leader, serial ?? "synthetic-cab-" + leader, ip),
            Myplayer = new Player { BanapassportAmId = leader + 100000 },
            World = new World { MuchaGameId = "synthetic-game", Version = 1, WorldId = 14 },
            MatchingTimeout = 150,
        };
        if (partner != 0)
            e.Groups.Add(new Request.EntryMatching.Group
            {
                Client = Cab(partner, "synthetic-partner-" + partner, ip),
                Player = new Player { BanapassportAmId = partner + 100000 },
            });
        return e;
    }

    private static (Matchmaker Mm, List<JsonElement> Events) New()
    {
        var events = new List<JsonElement>();
        var mm = new Matchmaker(allowPartial: false, seed: 1) { StaleAfter = 10000, TeamUpCancelGraceSeconds = 0 };
        mm.Log = line =>
        {
            if (line.StartsWith("PAIR-DIAG ", StringComparison.Ordinal))
                events.Add(JsonDocument.Parse(line["PAIR-DIAG ".Length..]).RootElement.Clone());
        };
        return (mm, events);
    }

    private static JsonElement Last(List<JsonElement> events, string ev, string? decision = null) =>
        events.Last(e => Text(e, "event") == ev && (decision == null || Text(e, "decision") == decision));

    private static string Text(JsonElement ev, string key) => ev.GetProperty(key).GetString()!;

    private static Matchmaker.Room Room(Matchmaker mm, Request.EntryMatching a, Request.EntryMatching b)
    {
        mm.Entry(a, 1);
        mm.Entry(b, 1);
        return mm.Check(a.Myclient.NodeId, 2).Room!;
    }

    private static ResultSave Result(uint room, uint pilot, uint partner, bool win) => new()
    {
        PilotId = pilot, SessionId = "private-session-secret",
        Result = new ResultSave.PlayResultGroup
        {
            RoomId = room, WinFlag = win,
            Partner = new nue.protocol.exvs.AdversaryManGroup { PilotId = partner, CpuFlag = 0 },
        },
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResultBoundaryAndIntactContinueKeepExactPairButNotOpponentCorrelation(bool win)
    {
        var (mm, events) = New();
        mm.RegisterIssued(new uint[] { 10, 11 }, now: 0.1);
        var a = Entry(10, 20);
        var b = Entry(30, 40, serial: "opponent");
        var room = Room(mm, a, b);
        Assert.NotNull(room);
        mm.NotePairResult(Result(room.RoomId, 100010, 100020, win), 30);
        mm.NotePairResult(Result(room.RoomId, 100030, 100040, !win), 30);
        var result = events.First(e => Text(e, "event") == "result");
        Assert.Equal(win, result.GetProperty("win").GetBoolean());
        Assert.Equal("incoming-result-claim", Text(result, "evidence"));
        Assert.Equal("same-side-room-pilot-claim", Text(result, "partner_link"));
        Assert.NotEqual(Text(result, "pair"), Text(Last(events, "result"), "pair"));
        mm.NotePairResult(Result(room.RoomId, 100010, 100020, win), 31);
        Assert.Equal(2, events.Count(e => Text(e, "event") == "result"));
        a.ApplyId++;
        mm.Entry(a, 35);
        var continued = Last(events, "entry");
        Assert.Equal(Text(result, "pair"), Text(continued, "pair"));
        Assert.Equal(Text(result, "cab"), Text(continued, "cab"));
        Assert.Equal(Text(result, "session"), Text(continued, "session"));
        Assert.Equal("leader", Text(continued, "role"));
        Assert.Equal(5, continued.GetProperty("members")[0].GetProperty("since_result_s").GetDouble());
        Assert.Contains(room.RoomId, continued.GetProperty("old_rooms").EnumerateArray().Select(x => x.GetUInt32()));
        b.ApplyId++;
        mm.Entry(b, 35);
        Assert.NotEqual(room.RoomId, mm.Check(10, 36).Room!.RoomId);
    }

    [Fact]
    public void RegistrationSourceIsAmbiguousAndLaterExactTupleLinksOldAndNewEpoch()
    {
        var (mm, events) = New();
        mm.RegisterIssued(new uint[] { 10, 11 }, now: 0.1);
        var a = Entry(10, 20);
        var room = Room(mm, a, Entry(30, 40, serial: "opponent", ip: "198.51.100.10"));
        mm.NotePairResult(Result(room.RoomId, 100010, 100020, true), 10);
        mm.Check(999, 65); // Existing retention logic detaches units, not evidence that a player pressed quit.
        mm.RegisterIssued(new uint[] { 50, 51 }, "192.0.2.10", 66);
        var old = Last(events, "registration-old-seat");
        Assert.Equal("IssueNodeId", Text(old, "request"));
        Assert.Equal("source-address-heuristic", Text(old, "evidence"));
        Assert.Equal("unknown", Text(old, "identity_link"));
        Assert.Equal(room.RoomId, old.GetProperty("room").GetUInt32());
        Assert.NotEqual(Text(old, "old_session"), Text(old, "new_session"));
        Assert.Equal(2, events.Count(e => Text(e, "event") == "registration-old-seat"));
        mm.Entry(Entry(50, serial: a.Myclient.PcbSerial), 67);
        var entry = Last(events, "entry");
        Assert.Equal(Text(old, "new_session"), Text(entry, "session"));
        var member = entry.GetProperty("members")[0];
        Assert.Equal("exact-serial-global-tuple", Text(member, "previous_link"));
        Assert.Equal(room.RoomId, member.GetProperty("previous_room").GetUInt32());
        Assert.Equal(Text(events.First(e => Text(e, "event") == "result"), "cab"), Text(entry, "cab"));
        mm.Entry(Entry(60, serial: a.Myclient.PcbSerial, ip: "203.0.113.10"), 68);
        Assert.Equal("unknown", Text(Last(events, "entry").GetProperty("members")[0], "previous_link"));
    }

    [Fact]
    public void CancelRoleOldApplyGuardCpuAndMissingPartnerAreObservedNotGuessed()
    {
        var (mm, events) = New();
        mm.Entry(Entry(10, 20), 1);
        mm.Cancel(10, 2, applyId: 99);
        Assert.Equal(1, mm.QueueLength);
        Assert.Equal("leader", Text(Last(events, "cancel", "ignored-old-apply"), "role"));
        mm.Cancel(20, 3, applyId: 99);
        Assert.Equal("member", Text(Last(events, "cancel", "drop-search"), "role"));
        Assert.Equal(0, mm.QueueLength);
        var cpu = Entry(30, 40);
        cpu.Groups[0].Client.Properties[0].PropertyValue = "N";
        mm.Entry(cpu, 4);
        Assert.Equal("cpu", Text(Last(events, "entry"), "partner"));
        mm.Cancel(30, 5);
        mm.Entry(Entry(50), 6);
        Assert.Equal("missing", Text(Last(events, "entry"), "partner"));
        mm.Cancel(999, 7);
        Assert.Equal("unknown", Text(Last(events, "cancel", "no-active-unit"), "role"));
    }

    [Fact]
    public void StaleTimeoutAndHumanOnlyPolicyAreBoundedAndDistinctFromIncomingCancel()
    {
        var (mm, events) = New();
        mm.PairNeverCpu = mm.PairPracticeSearch = true;
        mm.NoCpuPartner = true;
        mm.ContinuePairMode = Matchmaker.ContinuePairPolicy.VsCpu;
        mm.ContinuePairSeconds = 24;
        mm.Entry(Entry(10, 20), 1);
        for (var now = 2; now < 100; now += 3) Assert.Null(mm.Check(10, now).Room);
        Assert.Single(events, e => Text(e, "event") == "check-transition");
        var hold = Last(events, "policy-guard");
        Assert.Equal("human-only-hold-overrides-cpu-fallback", Text(hold, "decision"));
        Assert.True(hold.GetProperty("pair_practice_search").GetBoolean());
        Assert.True(hold.GetProperty("pair_never_cpu").GetBoolean());
        Assert.Single(events, e => Text(e, "event") == "policy-guard");
        mm.Check(10, 152);
        Assert.Equal("matching-timeout", Text(Last(events, "unit-end"), "decision"));
        Assert.DoesNotContain(events, e => Text(e, "event") == "cancel");
        mm.StaleAfter = 5;
        mm.Entry(Entry(30, 40), 160);
        mm.Check(999, 170);
        Assert.Equal("stale", Text(Last(events, "unit-end"), "decision"));
    }

    [Fact]
    public void ServerContinuationTimeoutAndSourceGuardsHaveExplicitProvenance()
    {
        var (mm, events) = New();
        mm.NoCpuPartner = true;
        mm.PairCpuFallbackSeconds = 100;
        mm.ContinuePairMode = Matchmaker.ContinuePairPolicy.Cancel;
        mm.ContinuePairScope = Matchmaker.ContinuePairScopeKind.AnyDuo;
        mm.ContinuePairSeconds = 10;
        mm.BindNodesToSource = true;
        mm.Entry(Entry(10, 20), 1, "192.0.2.10");
        for (var now = 2; now < 6; now++)
            Assert.Equal(ErrorCode.ErrMatchNoentry, mm.Check(10, now, "198.51.100.10").Code);
        mm.Cancel(10, 6, sourceIp: "198.51.100.10");
        Assert.Equal(1, mm.QueueLength);
        Assert.Equal(2, events.Count(e => Text(e, "event") == "source-guard"));
        Assert.Equal("CancelMatching", Text(Last(events, "source-guard"), "request"));
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(10, 12, "192.0.2.10").Code);
        var end = Last(events, "unit-end");
        Assert.Equal("continue-pair-timeout", Text(end, "decision"));
        Assert.Equal("none", Text(end, "request"));
        Assert.Equal("server-state", Text(end, "evidence"));
        Assert.DoesNotContain(events, e => Text(e, "event") == "cancel");
    }

    [Fact]
    public void CancelGraceIsExplicitAndDedupedWhileSearchSurvives()
    {
        var (mm, events) = New();
        mm.TeamUpCancelGraceSeconds = 10;
        mm.Entry(Entry(10, 20), 1);
        mm.Cancel(10, 2);
        mm.Cancel(10, 3);
        Assert.Single(events, e => Text(e, "event") == "cancel");
        Assert.Equal("ignored-cancel-grace", Text(Last(events, "cancel"), "decision"));
        Assert.Equal(ErrorCode.Success, mm.Check(10, 4).Code);
        Assert.Equal(1, mm.QueueLength);
    }

    [Fact]
    public void UnknownAndDuplicatePilotClaimsNeverBecomeExactIdentity()
    {
        var (mm, events) = New();
        var a = Entry(10, 20);
        a.Groups[0].Player.BanapassportAmId = a.Myplayer.BanapassportAmId;
        var b = Entry(30, 40);
        b.World.MuchaGameId = a.World.MuchaGameId;
        var room = Room(mm, a, b);
        mm.NotePairResult(Result(room.RoomId, 100010, 100030, false), 10);
        var result = Last(events, "result");
        Assert.Equal("unknown", Text(result, "cab"));
        Assert.Equal("unknown", Text(result, "session"));
        Assert.Equal("unknown", Text(result, "identity_link"));
        mm.NotePairResult(Result(98765, 100010, 100020, true), 11);
        Assert.Equal("unknown", Text(Last(events, "result"), "pair"));
    }

    [Fact]
    public void ReusedNodeWithDifferentCabinetCannotInheritResultDurationOrOldRoom()
    {
        var (mm, events) = New();
        var room = Room(mm, Entry(10, 20), Entry(30, 40));
        mm.NotePairResult(Result(room.RoomId, 100010, 100020, true), 30);
        mm.Check(999, 65);
        mm.Entry(Entry(10, serial: "unrelated-cabinet"), 66);
        var incoming = Last(events, "entry");
        Assert.Empty(incoming.GetProperty("old_rooms").EnumerateArray());
        var member = incoming.GetProperty("members")[0];
        Assert.Equal(JsonValueKind.Null, member.GetProperty("since_result_s").ValueKind);
        Assert.Equal("unknown", Text(member, "previous_link"));
        Assert.NotEqual(Text(Last(events, "result"), "cab"), Text(incoming, "cab"));
    }

    [Fact]
    public void PrivateInputsAndControlCharactersNeverAppearAndBootsCannotBeJoined()
    {
        var (mm, events) = New();
        const string malicious = "private-serial\r\nPAIR-DIAG {\"forged\":true}\u001b[31m";
        var a = Entry(10, 20, serial: malicious);
        a.Myplayer.BanapassportAmId = 126543210;
        a.World.MuchaGameId = "private-token";
        var b = Entry(30, 40);
        b.World.MuchaGameId = a.World.MuchaGameId;
        var room = Room(mm, a, b);
        mm.NotePairResult(Result(room.RoomId, 126543210, 100020, true), 10);
        mm.Cancel(10, 11);
        var json = string.Join("\n", events.Select(e => e.GetRawText()));
        foreach (var secret in new[] { "private-serial", "forged", "private-token", "private-session-secret", "126543210", "192.0.2.10" })
            Assert.DoesNotContain(secret, json);
        Assert.DoesNotContain('\r', json);
        Assert.All(events, e => Assert.Equal("unknown", Text(e, "game_reason")));
        var (other, otherEvents) = New();
        other.Entry(a, 1);
        Assert.NotEqual(Text(Last(events, "entry"), "boot"), Text(Last(otherEvents, "entry"), "boot"));
        Assert.NotEqual(Text(events.First(e => Text(e, "event") == "entry"), "cab"), Text(Last(otherEvents, "entry"), "cab"));
        var noAddress = Entry(99);
        noAddress.Myclient.GlobalIpaddress = "";
        mm.Entry(noAddress, 12);
        Assert.Equal("unknown", Text(Last(events, "entry"), "cab"));
    }

    [Fact]
    public void ThrowingDiagnosticsSinkDoesNotChangeBusinessOutputs()
    {
        static (ErrorCode Entry, ErrorCode OldCancel, ErrorCode Cancel, int Queue) Run(bool fail)
        {
            var mm = new Matchmaker(allowPartial: false, seed: 1) { StaleAfter = 10000 };
            mm.Log = line =>
            {
                if (fail && line.StartsWith("PAIR-DIAG ", StringComparison.Ordinal))
                    throw new InvalidOperationException("synthetic diagnostics sink failure");
            };
            mm.RegisterIssued(new uint[] { 10, 11 }, "192.0.2.10", 0.1);
            var code = mm.Entry(Entry(10, 20), 1);
            mm.Cancel(10, 2, 99);
            var old = mm.Check(10, 3).Code;
            mm.NotePairResult(Result(123, 100010, 100020, true), 4);
            mm.Cancel(20, 5);
            return (code, old, mm.Check(10, 6).Code, mm.QueueLength);
        }
        Assert.Equal(Run(false), Run(true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GlobalBudgetCapsUnknownAndChangedRequestsThenSummarizesAndResumes(bool sinkFails)
    {
        var (mm, events) = New();
        var capture = mm.Log!;
        mm.Log = line =>
        {
            capture(line);
            if (sinkFails && line.StartsWith("PAIR-DIAG ", StringComparison.Ordinal))
                throw new InvalidOperationException("synthetic diagnostics sink failure");
        };
        for (uint i = 0; i < 300; i++)
        {
            mm.NotePairResult(Result(900000 + i, 100010, 100020, true), 1);
            Assert.Equal(ErrorCode.ErrMatchNoentry, mm.Check(900000 + i, 1).Code);
        }
        Assert.Equal(256, events.Count);
        Assert.DoesNotContain(events, e => Text(e, "event") == "suppression-summary");
        mm.NotePairResult(Result(999999, 100010, 100020, false), 60.99);
        Assert.Equal(256, events.Count);
        mm.NotePairResult(Result(999999, 100010, 100020, false), 61);
        Assert.Equal(258, events.Count);
        var summary = Assert.Single(events, e => Text(e, "event") == "suppression-summary");
        Assert.Equal(345, summary.GetProperty("suppressed").GetInt64());
        Assert.Equal(256, summary.GetProperty("attempted_lines").GetInt32());
        Assert.Equal(256, summary.GetProperty("line_limit").GetInt32());
        Assert.Equal(60, summary.GetProperty("window_seconds").GetDouble());
        Assert.Equal("none", Text(summary, "request"));
        Assert.Equal("unknown", Text(summary, "game_reason"));
        Assert.False(Last(events, "result").GetProperty("win").GetBoolean());
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(10, 20), 62));
        Assert.Equal("queued", Text(Last(events, "entry-answer"), "decision"));
        Assert.Equal(1, mm.QueueLength);
        for (uint i = 0; i < 300; i++) mm.Check(1000000 + i, 62);
        // The summary consumes a slot too: neither fixed window can exceed 256 sink attempts.
        Assert.Equal(512, events.Count);
    }
}
