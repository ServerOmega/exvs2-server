using System.Text;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-11-23 federation trust T0] Signed, hash-chained match log on disk + watch-only result check.</summary>
public sealed class FedMatchLogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fedlog-tests-" + Guid.NewGuid().ToString("n"));
    private readonly FedKey _key = FedKey.Create();
    private double _offset;
    private readonly DateTimeOffset _t0 = DateTimeOffset.UtcNow;
    private DateTimeOffset Utc() => _t0.AddSeconds(_offset);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string Dir(string name = "log") => Path.Combine(_root, name);

    private static FedMatchLogConfigurations Cfg(int segKb = 8192, int segs = 32, double windowHours = 24) =>
        new() { Enabled = true, MaxSegmentKb = segKb, MaxSegments = segs, ClaimWindowHours = windowHours };

    private FedMatchLog Log(FedMatchLogConfigurations? cfg = null, string name = "log") => new(Dir(name), _key, cfg ?? Cfg(), Utc);

    private FedResultWatch Watch(FedMatchLogConfigurations? cfg = null, string name = "log")
    {
        var c = cfg ?? Cfg();
        var w = new FedResultWatch(Log(c, name), _key, c, Utc) { HostOfRoom = r => Matchmaker.IsFedRoomId(r) ? _key.ServerId : null };
        return w;
    }

    private static string Seg(string dir) => Directory.GetFiles(dir, "matchlog-*.jsonl").OrderBy(x => x).Last();

    // ---------------- the log itself ----------------

    [Fact]
    public void Append_ChainsAndSigns_AndSurvivesRestart()
    {
        var log = Log();
        for (var i = 0; i < 5; i++) log.Append("test", new JsonObject { ["i"] = i }, out _);
        var head = log.HeadHash;
        Assert.Equal(5, log.HeadN);
        Assert.True(log.Verify().Ok);

        var again = Log();   // restart
        Assert.Equal(5, again.HeadN);
        Assert.Equal(head, again.HeadHash);
        again.Append("test", new JsonObject { ["i"] = 5 }, out _);
        var v = again.Verify();
        Assert.True(v.Ok, v.Error);
        Assert.Equal(6, v.Entries);
        var lines = File.ReadAllLines(Seg(Dir()));
        Assert.Equal(6, lines.Length);
        var first = JsonNode.Parse(lines[0])!.AsObject();
        Assert.Equal(FedMatchLog.Genesis, (string?)first["prev"]);
        Assert.Equal(FedMatchLog.HashOf(first), (string?)JsonNode.Parse(lines[1])!["prev"]);
        Assert.Equal(_key.ServerId, (string?)first["log"]);
    }

    [Fact]
    public void Tamper_EditedEntry_IsDetected_AndNotHidden()
    {
        var log = Log();
        for (var i = 0; i < 4; i++) log.Append("result-claim", new JsonObject { ["outcome"] = "loss", ["i"] = i }, out _);
        var path = Seg(Dir());
        var lines = File.ReadAllLines(path);
        lines[1] = lines[1].Replace("\"loss\"", "\"win\"");   // rewrite history: loss -> win
        File.WriteAllLines(path, lines);

        var v = Log().Verify();
        Assert.False(v.Ok);
        Assert.Equal(2, v.BadAt);
        Assert.Contains("signature", v.Error);
        // the edited entry is still on disk (open never removes tamper evidence)
        Assert.Equal(4, File.ReadAllLines(path).Length);
    }

    [Fact]
    public void Tamper_ResignedWithAnotherKey_OrDeletedEntry_IsDetected()
    {
        var log = Log();
        for (var i = 0; i < 4; i++) log.Append("x", new JsonObject { ["i"] = i }, out _);
        var path = Seg(Dir());
        var lines = File.ReadAllLines(path).ToList();

        // a forger with another key re-signs entry 3 (same n / prev, new body)
        var other = FedKey.Create();
        var e = JsonNode.Parse(lines[2])!.AsObject();
        e["body"] = new JsonObject { ["i"] = 99 };
        e["sig"] = other.Sign(FedCanonical.Bytes(e));
        var forged = lines.ToList();
        forged[2] = Encoding.UTF8.GetString(FedCanonical.Bytes(e, null));
        File.WriteAllLines(path, forged);
        Assert.False(Log().Verify().Ok);

        // dropping an entry breaks n / prev
        var dropped = lines.ToList();
        dropped.RemoveAt(1);
        File.WriteAllLines(path, dropped);
        var v = Log().Verify();
        Assert.False(v.Ok);
        Assert.Equal(2, v.BadAt);
    }

    [Fact]
    public void TornTail_IsMovedAside_AndTheLogContinues()
    {
        var log = Log();
        for (var i = 0; i < 3; i++) log.Append("x", new JsonObject { ["i"] = i }, out _);
        var path = Seg(Dir());
        File.AppendAllText(path, "{\"type\":\"exvs2.log-entry\",\"v\":1,\"log\":\"srv1-");   // crash mid-write

        var again = Log();
        Assert.Equal(3, again.HeadN);
        Assert.Equal(1, again.TornTailsCut);
        Assert.Single(Directory.GetFiles(Dir(), "*.corrupt-*"));
        again.Append("x", new JsonObject { ["i"] = 3 }, out _);
        var v = again.Verify();
        Assert.True(v.Ok, v.Error);
        Assert.Equal(4, v.Entries);
    }

    [Fact]
    public void TornTail_GarbageLine_AndMissingNewline_AreHandled()
    {
        var log = Log();
        log.Append("x", new JsonObject { ["i"] = 0 }, out _);
        log.Append("x", new JsonObject { ["i"] = 1 }, out _);
        var path = Seg(Dir());
        // a whole valid entry without its trailing newline is kept
        var bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, bytes[..^1]);
        var a = Log();
        Assert.Equal(2, a.HeadN);
        a.Append("x", new JsonObject { ["i"] = 2 }, out _);
        Assert.True(a.Verify().Ok);
        // a block of zero bytes after a power cut
        File.AppendAllText(path, new string('\0', 40) + "\n");
        var b = Log();
        Assert.Equal(3, b.HeadN);
        Assert.True(b.Verify().Ok);
    }

    [Fact]
    public void Rotation_BoundsTheDisk_AndTheRetainedChainStillVerifies()
    {
        var cfg = Cfg(segKb: 16, segs: 3);
        var log = Log(cfg);
        var pad = new string('p', 400);
        for (var i = 0; i < 300; i++) log.Append("x", new JsonObject { ["i"] = i, ["pad"] = pad }, out _);
        Assert.True(log.SegmentCount <= 3);
        Assert.True(log.SizeBytes <= 3 * 16 * 1024 + 2048);
        Assert.True(log.FirstN > 1);
        Assert.True(File.Exists(Path.Combine(Dir(), "matchlog-pruned.json")));
        var v = log.Verify();
        Assert.True(v.Ok, v.Error);
        Assert.Equal(300, v.HeadN);
        var again = Log(cfg);
        Assert.Equal(300, again.HeadN);
        Assert.True(again.Verify().Ok);
        // a page read for peers starts at the first retained entry
        var page = again.Read(1, 10, 100_000);
        Assert.Equal(again.FirstN, (long?)page[0]["n"]);
    }

    [Fact]
    public void Read_PagesByNumberAndSize()
    {
        var log = Log();
        for (var i = 0; i < 50; i++) log.Append("x", new JsonObject { ["i"] = i }, out _);
        var page = log.Read(10, 5, 100_000);
        Assert.Equal(new long[] { 10, 11, 12, 13, 14 }, page.Select(e => (long)e["n"]!));
        Assert.Single(log.Read(10, 50, 10));   // at least one entry even when it alone exceeds maxBytes
    }

    // ---------------- watch-only verdicts ----------------

    private static uint Room(uint seq, uint block = 7) => 0x80000000u | ((block & 0xFFFu) << 19) | seq;

    private JsonObject Record(uint room, string peer, uint myPilot, uint peerPilot, long? at = null) => new()
    {
        ["type"] = "exvs2.match-record", ["v"] = 1, ["matchId"] = $"{_key.ServerId}/{room}/offer{room}", ["host"] = _key.ServerId,
        ["roomId"] = room, ["world"] = 20, ["mode"] = "1on1", ["committedAt"] = at ?? Utc().ToUnixTimeSeconds(),
        ["sides"] = new JsonArray(
            new JsonObject { ["team"] = 0, ["gids"] = new JsonArray($"{_key.ServerId}/{myPilot}") },
            new JsonObject { ["team"] = 1, ["gids"] = new JsonArray($"{peer}/{peerPilot}") }),
    };

    private JsonObject PeerClaim(uint room, string peer, uint pilot, string outcome) => new()
    {
        ["type"] = "exvs2.result-claim", ["v"] = 1, ["by"] = peer, ["host"] = _key.ServerId, ["roomId"] = room, ["matchId"] = "",
        ["gid"] = $"{peer}/{pilot}", ["outcome"] = outcome, ["resultHash"] = "", ["at"] = Utc().ToUnixTimeSeconds(), ["sig"] = "x",
    };

    private const string Peer = "srv1-peerpeerpeerpeerpe";

    [Fact]
    public void RecordNow_IsOnDiskBeforeAnyPump_SoACrashAfterTheCommitKeepsIt()
    {
        // [2026-11-23 fed-release] lab S6-2: the host queued its record until the next tick; a crash in between lost it
        var w = Watch();
        var room = Room(40);
        Assert.True(w.RecordNow(Record(room, Peer, 7_000_001, 9_000_001)));
        Assert.Equal(1, w.Log.HeadN);   // written and fsynced, no Pump
        Assert.Equal(1, w.RecordsWrittenAtCommit);
        Assert.True(w.RecordNow(Record(room, Peer, 7_000_001, 9_000_001)));   // a retried commit: still one record
        Assert.Equal(1, w.Log.HeadN);
        // "crash": a new process opens the same log and still has the record, so the claims find it
        var after = Watch();
        Assert.Equal(1, after.RecordsLogged);
        after.OnLocalResult(7_000_001, room, FedOutcome.Win, "h1", "local");
        after.OnPeerClaim(PeerClaim(room, Peer, 9_000_001, FedOutcome.Loss));
        after.Pump();
        Assert.Equal(1, after.VerifiedCount);
    }

    [Fact]
    public void BothSidesAgree_IsVerified_Once()
    {
        var w = Watch();
        var room = Room(1);
        w.OnRecord(Record(room, Peer, 7_000_001, 9_000_001));
        w.OnLocalResult(7_000_001, room, FedOutcome.Win, "h1", "local");
        w.OnPeerClaim(PeerClaim(room, Peer, 9_000_001, FedOutcome.Loss));
        w.Pump();
        Assert.Equal(1, w.VerifiedCount);
        Assert.Equal(0, w.DisputedCount + w.IncompleteCount);
        var head = w.Log.HeadN;   // record + 2 claims + verdict
        Assert.Equal(4, head);
        w.Pump();
        Assert.Equal(head, w.Log.HeadN);   // nothing written twice
        var s = w.StatusJson(verify: true);
        Assert.Equal(1, (long)s["agree"]!);
        Assert.True((bool)s["chain"]!["ok"]!);
        Assert.Equal(1, (long)s["peers"]![0]!["agree"]!);
    }

    [Theory]
    [InlineData("win", "win", "both-win")]
    [InlineData("loss", "loss", "both-loss")]
    [InlineData("draw", "win", "draw-vs-result")]
    public void BothSidesDisagree_IsDisputed(string mine, string theirs, string reason)
    {
        var w = Watch();
        var room = Room(2);
        w.OnRecord(Record(room, Peer, 7_000_001, 9_000_001));
        w.OnLocalResult(7_000_001, room, mine, "", "local");
        w.OnPeerClaim(PeerClaim(room, Peer, 9_000_001, theirs));
        w.Pump();
        Assert.Equal(1, w.DisputedCount);
        Assert.Equal(0, w.VerifiedCount);
        Assert.Contains(reason, w.StatusJson()["reasons"]!.AsObject().Select(kv => kv.Key));
    }

    [Fact]
    public void Abandon_AgreesWithTheOtherSidesResult_ButBothSidesAbandoningIsANoContest()
    {
        // [2026-11-23 confirmed leaderboard] abandon rule: the cab that dropped still claims ("abandon"); it never contradicts
        // the result of the cabs that finished (T0 counted it as a mismatch)
        var w = Watch();
        var room = Room(2);
        w.OnRecord(Record(room, Peer, 7_000_001, 9_000_001));
        w.OnLocalResult(7_000_001, room, FedOutcome.Win, "", "local");
        w.OnPeerClaim(PeerClaim(room, Peer, 9_000_001, FedOutcome.Abandon));
        var both = Room(3);
        w.OnRecord(Record(both, Peer, 7_000_002, 9_000_002));
        w.OnLocalResult(7_000_002, both, FedOutcome.Abandon, "", "local");
        w.OnPeerClaim(PeerClaim(both, Peer, 9_000_002, FedOutcome.Abandon));
        w.Pump();
        Assert.Equal(2, w.VerifiedCount);
        Assert.Equal(0, w.DisputedCount);
    }

    [Fact]
    public void OneSideNeverClaims_IsWaiting_ThenMissingAfterTheWindow()
    {
        var w = Watch(Cfg(windowHours: 1));
        var room = Room(3);
        w.OnRecord(Record(room, Peer, 7_000_001, 9_000_001));
        w.OnLocalResult(7_000_001, room, FedOutcome.Win, "", "local");
        w.Pump();
        Assert.Equal(1, (int)w.StatusJson()["pending"]!);
        Assert.Equal(0, w.IncompleteCount);
        _offset += 3601;
        w.Pump();
        Assert.Equal(1, w.IncompleteCount);
        Assert.Equal(0, (int)w.StatusJson()["pending"]!);
    }

    [Fact]
    public void ClaimForAPlayerNotInTheRecord_IsRefused_AndDoesNotDecideTheMatch_NoRecordIsDisputed()
    {
        // [fed-release] a stray claim (a gid that didn't play) is refused at claim time and never part of the verdict
        var w = Watch(Cfg(windowHours: 1));
        var room = Room(4);
        w.OnRecord(Record(room, Peer, 7_000_001, 9_000_001));
        w.Pump();
        Assert.Equal(FedResultWatch.NotInMatch, w.CheckClaim(room, $"{Peer}/9_000_777".Replace("_", ""), asHost: true));
        Assert.Null(w.CheckClaim(room, $"{Peer}/9000001", asHost: true));
        Assert.Null(w.CheckClaim(Room(99), $"{Peer}/9000001", asHost: true));   // no record known: can't tell, accepted
        w.OnLocalResult(7_000_001, room, FedOutcome.Win, "", "local");
        w.OnPeerClaim(PeerClaim(room, Peer, 9_000_777, FedOutcome.Win));     // got in anyway (sent before the record): ignored
        w.OnLocalResult(7_000_777, room, FedOutcome.Loss, "", "local");     // our own card server, a pilot not in the room
        w.OnPeerClaim(PeerClaim(room, Peer, 9_000_001, FedOutcome.Loss));
        w.OnLocalResult(7_000_002, Room(5), FedOutcome.Win, "", "local");   // a room with no record at all
        w.Pump();
        Assert.Equal(1, w.VerifiedCount);   // the two who played agree: the stray claims don't poison it
        _offset += 3601;
        w.Pump();
        var reasons = w.StatusJson()["reasons"]!.AsObject().Select(kv => kv.Key).ToList();
        Assert.DoesNotContain("player-not-in-record", reasons);
        Assert.Contains("no-record", reasons);
        Assert.Equal(1, w.DisputedCount);
        Assert.Equal(3, w.ClaimsNotInRecord);
    }

    [Fact]
    public void WatchOnly_ThreeOfFourMatchingClaims_IsNotVerified()
    {
        // [fed-release / lab R8] T0 without the leaderboard gate: every human seat must claim; 3 consistent claims of 4 stay
        // waiting and end incomplete (missing-cab) when the window passes
        var w = Watch(Cfg(windowHours: 1));
        var room = Room(7);
        var rec = Record(room, Peer, 7_000_001, 9_000_001);
        ((JsonArray)rec["sides"]![0]!["gids"]!).Add($"{_key.ServerId}/7000002");
        ((JsonArray)rec["sides"]![1]!["gids"]!).Add($"{Peer}/9000002");
        w.OnRecord(rec);
        w.OnLocalResult(7_000_001, room, FedOutcome.Win, "", "local");
        w.OnLocalResult(7_000_002, room, FedOutcome.Win, "", "local");
        w.OnPeerClaim(PeerClaim(room, Peer, 9_000_001, FedOutcome.Loss));
        w.Pump();
        Assert.Equal(0, w.VerifiedCount + w.IncompleteCount);
        _offset += 3601;
        w.Pump();
        Assert.Equal(0, w.VerifiedCount);
        Assert.Equal(1, w.IncompleteCount);
        Assert.Contains("missing-cab", w.StatusJson()["reasons"]!.AsObject().Select(kv => kv.Key));
    }

    [Fact]
    public void RetriedSave_IsOneClaim_AndLocalRoomsAreIgnored()
    {
        var w = Watch();
        var room = Room(6);
        w.OnRecord(Record(room, Peer, 7_000_001, 9_000_001));
        w.OnRecord(Record(room, Peer, 7_000_001, 9_000_001));   // the same record again (commit retried)
        Assert.True(w.OnLocalResult(7_000_001, room, FedOutcome.Win, "h", "local"));
        Assert.True(w.OnLocalResult(7_000_001, room, FedOutcome.Win, "h", "local"));
        Assert.False(w.OnLocalResult(7_000_001, 12345, FedOutcome.Win, "h", "local"));   // a same-server room: not watched
        w.Pump();
        Assert.Equal(2, w.Log.HeadN);   // 1 record + 1 claim
        Assert.Equal(1, w.ClaimsDuplicate);
        Assert.Equal(1, w.ClaimsNotFed);
    }

    [Fact]
    public void Restart_KeepsCounts_DoesNotRewriteVerdicts_AndFinishesWaitingMatches()
    {
        var w = Watch(Cfg(windowHours: 1));
        var a = Room(7);
        var b = Room(8);
        w.OnRecord(Record(a, Peer, 7_000_001, 9_000_001));
        w.OnLocalResult(7_000_001, a, FedOutcome.Win, "", "local");
        w.OnPeerClaim(PeerClaim(a, Peer, 9_000_001, FedOutcome.Loss));
        w.OnRecord(Record(b, Peer, 7_000_002, 9_000_002));
        w.OnLocalResult(7_000_002, b, FedOutcome.Loss, "", "local");
        w.Pump();
        Assert.Equal(1, w.VerifiedCount);
        var head = w.Log.HeadN;

        var w2 = Watch(Cfg(windowHours: 1));   // restart
        Assert.Equal(1, w2.VerifiedCount);
        w2.Pump();
        Assert.Equal(head, w2.Log.HeadN);
        // the waiting match is finished after the restart: its other claim arrives late
        w2.OnPeerClaim(PeerClaim(b, Peer, 9_000_002, FedOutcome.Win));
        w2.Pump();
        Assert.Equal(2, w2.VerifiedCount);
        // a retried claim after the restart is still a duplicate
        Assert.True(w2.OnLocalResult(7_000_002, b, FedOutcome.Loss, "", "local"));
        w2.Pump();
        Assert.Equal(head + 2, w2.Log.HeadN);   // + peer claim + verdict
        Assert.True(w2.Log.Verify().Ok);
    }

    [Fact]
    public void WatchHoldsNoReferenceToStatsBoardsOrRooms()
    {
        // structural guarantee: no field of these types can reach cards, stats, the board rows or rooms. [2026-11-23
        // confirmed leaderboard] the one exception is the confirm ledger (its own counters), which itself holds none of them
        var forbidden = new[] { typeof(Matchmaker), typeof(LeaderboardStore), typeof(PlayerProfileStore), typeof(PlayerPresenceStore), typeof(FriendStore), typeof(FederationNode) };
        foreach (var t in new[] { typeof(FedResultWatch), typeof(FedMatchLog), typeof(ConfirmedLeaderboard) })
            foreach (var f in t.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public))
            {
                Assert.DoesNotContain(f.FieldType, forbidden);
                Assert.DoesNotContain("DbContext", f.FieldType.FullName ?? "");
                if (f.FieldType != typeof(ConfirmedLeaderboard))
                    Assert.DoesNotContain("LeaderboardStore", f.FieldType.FullName ?? "");
            }
    }

    [Fact]
    public void LogNeverContainsSecretsOrAddresses()
    {
        var w = Watch();
        var room = Room(9);
        w.OnRecord(Record(room, Peer, 7_000_001, 9_000_001));
        w.OnLocalResult(7_000_001, room, FedOutcome.Win, "sha256:abc", "local");
        w.Pump();
        var text = File.ReadAllText(Seg(Dir()));
        Assert.DoesNotContain("BEGIN", text);
        Assert.DoesNotContain(Convert.ToBase64String(_key.ExportPkcs8()), text);
        Assert.DoesNotMatch(@"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b", text);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Seg(Dir())));
    }

    [Fact]
    public void ContinuedTagTeam_ClaimWithThisServersPrefix_IsAcceptedUnderTheTeamHomeGid()
    {
        // [2026-11-23 result-fixes] a cab that continued into a cross-server tag team is listed under the team's
        // home, but its Client still posts the claim with this matchmaker's prefix (same wire pilot id)
        var w = Watch(Cfg(windowHours: 1));
        var room = Room(50);
        var teamHome = "srv1-taipeitaipetaipeitai";
        var rec = new JsonObject
        {
            ["type"] = "exvs2.match-record", ["v"] = 1, ["matchId"] = $"{_key.ServerId}/{room}/offer{room}",
            ["host"] = _key.ServerId, ["roomId"] = room, ["world"] = 14, ["mode"] = "2on2",
            ["committedAt"] = Utc().ToUnixTimeSeconds(),
            ["sides"] = new JsonArray(
                new JsonObject { ["team"] = 0, ["gids"] = new JsonArray($"{teamHome}/7000001", $"{teamHome}/7000002") },
                new JsonObject { ["team"] = 1, ["gids"] = new JsonArray($"{Peer}/9000001", $"{Peer}/9000002") }),
        };
        w.OnRecord(rec);
        w.Pump();
        Assert.Null(w.CheckClaim(room, $"{_key.ServerId}/7000001", asHost: true));
        Assert.Equal($"{teamHome}/7000001", FedResultWatch.CanonicalGid(new[] { $"{teamHome}/7000001", $"{teamHome}/7000002", $"{Peer}/9000001", $"{Peer}/9000002" }, $"{_key.ServerId}/7000001"));
        Assert.Equal(FedResultWatch.NotInMatch, w.CheckClaim(room, $"{_key.ServerId}/7000999", asHost: true));
        w.OnLocalResult(7_000_001, room, FedOutcome.Win, "", "local");
        w.OnLocalResult(7_000_002, room, FedOutcome.Win, "", "local");
        w.OnPeerClaim(PeerClaim(room, Peer, 9_000_001, FedOutcome.Loss));
        w.OnPeerClaim(PeerClaim(room, Peer, 9_000_002, FedOutcome.Loss));
        w.Pump();
        Assert.Equal(1, w.VerifiedCount);
        Assert.Equal(0, w.DisputedCount);
        Assert.Equal(1, w.ClaimsNotInRecord); // the stray CheckClaim only; the remapped local claims were accepted
        Assert.Equal(2, w.ClaimsLocal);
    }

}
