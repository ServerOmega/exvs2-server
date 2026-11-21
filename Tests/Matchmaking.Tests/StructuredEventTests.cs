using System.Text.Json;
using ServerInfinite.Lobbies;
using ServerInfinite.Matchmaking;
using Xunit;
using G = nue.protocol.exvs;
using M = nue.protocol.mms;

namespace Matchmaking.Tests;

// exvs2-lobbies 2026-11-17: structured match events (schema v1), the background writer, masking and the timeline.
// All ids, serials and IPs below are fake (documentation ranges 192.0.2.0/24, 198.51.100.0/24, 203.0.113.0/24).
public class StructuredEventTests
{
    private const string SerialA = "289511281383", SerialB = "28951428P8SG";
    private const string IpA = "203.0.113.77", IpB = "198.51.100.23";
    private const string AccessCode = "01234567890123456789", ChipId = "CHIP0123456789AB", Secret = "tag-secret-XYZ123";
    private static readonly string[] Secrets = { SerialA, SerialB, IpA, IpB, AccessCode, ChipId, Secret, "8000111", "8000222" };

    // ---------------------------------------------------------------- helpers

    private static M.Client Cl(uint node, string serial, string ip)
    {
        var c = new M.Client
        {
            NodeId = node, PcbSerial = serial, LocId = "JPN0JPN1", PrefCode = 13, GlobalIpaddress = ip,
            NatMappingType = M.NatMappingType.NmEndpointIndependent, NatFilteringType = M.NatFilteringType.NfEndpointIndependent,
        };
        c.Properties.Add(new M.Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private static M.Request.EntryMatching Entry(uint node, string serial, string ip, uint am, uint apply = 6, uint world = 20)
    {
        var e = new M.Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cl(node, serial, ip), MatchingTimeout = 150,
            Myplayer = new M.Player { BanapassportAmId = am },
            World = new M.World { MuchaGameId = "GIB1", Version = 1, WorldId = world },
        };
        e.Myplayer.Parameters.Add(new M.Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new M.Player.Parameter { AttributeId = 2, parameter = 0 });
        return e;
    }

    private static Matchmaker NewMm(ListEventSink sink, bool roomEnd = true) =>
        new(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, RoomEndLog = roomEnd, Events = sink.Emit, BootId = "t3k9qa",
        };

    private static G.Request Game(G.MethodType t, string serial) => new()
    {
        Type = t, RequestId = t + "-1", PcbSerial = serial, LocId = "JPN0JPN1", Token = AccessCode,
    };

    private static G.Request CheckComm(string serial, uint apply, G.UdpHpResultType udp = G.UdpHpResultType.UdphpSuccess, string otherSerial = SerialB)
    {
        var r = Game(G.MethodType.MthdCheckCommunication, serial);
        r.check_communication = new G.Request.CheckCommunication
        {
            StartDate = 1794730093, EndDate = 1794730135, ApplyId = apply, MatchingTryNum = 1, FoundPlayerFlag = true,
            UdpHpResult = udp, PilotId = 8000111,
            stun_result = new G.Request.CheckCommunication.StunResult(),
        };
        r.check_communication.Players.Add(new G.Request.CheckCommunication.OtherPlayerInfo
        {
            LocId = "JPN0JPN1", PcbSerial = otherSerial, PilotId = 8000222, Rtt = 16,
        });
        return r;
    }

    private static G.Request BattleLog(string serial)
    {
        var r = Game(G.MethodType.MthdSaveBattleLogOn, serial);
        r.save_battle_log_on = new G.Request.SaveBattleLogOn
        {
            SessionId = AccessCode,
            BattleLog = new G.Request.SaveBattleLogOn.BattleLogGroup { OnlineMatchingMode = G.OnlineMatchingMode.OmmFes },
        };
        r.save_battle_log_on.BattleLog.Pilots.Add(new G.Request.SaveBattleLogOn.BattleLogGroup.PilotGroup { IsHuman = true, PilotId = 8000111 });
        r.save_battle_log_on.BattleLog.Pilots.Add(new G.Request.SaveBattleLogOn.BattleLogGroup.PilotGroup { IsHuman = true, PilotId = 8000222 });
        return r;
    }

    private static G.Request Result(string serial, uint room)
    {
        var r = Game(G.MethodType.MthdSaveVsmOnResult, serial);
        r.save_vsm_on_result = new G.Request.SaveVsmOnResult
        {
            PilotId = 8000111, SessionId = AccessCode,
            Result = new G.Request.SaveVsmOnResult.PlayResultGroup { RoomId = room, WinFlag = true, VsElapsedTime = 150, PlayedAt = 1794730300 },
            NetworkReport = new G.NetworkReport(),
        };
        r.save_vsm_on_result.NetworkReport.PcbDatas.Add(new G.NetworkReport.NetworkReportPcbData { PcbSerial = SerialB, LocId = IpB, Rtt = 20, MaxRtt = 33, PacketLostRate = 0.01f });
        return r;
    }

    private static G.Request LoadCard(string serial)
    {
        var r = Game(G.MethodType.MthdLoadCard, serial);
        r.load_card = new G.Request.LoadCard { SessionId = AccessCode, PilotId = 8000111 };
        return r;
    }

    private static string Json(EventRecord e) => EventJson.Serialize(e, e.At ?? DateTimeOffset.Now);

    private static void AssertNoSecrets(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            foreach (var s in Secrets)
                Assert.DoesNotContain(s, line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotMatch(@"(?<![\d.])\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}(?![\d])", line);   // no IPv4 at all
            using var doc = JsonDocument.Parse(line);                                                   // valid JSON
            foreach (var p in doc.RootElement.EnumerateObject())
                Assert.False(EventJson.IsForbiddenKey(p.Name), $"forbidden key {p.Name} in {line}");
        }
    }

    private sealed class Clock
    {
        public DateTimeOffset Now = new(2026, 11, 17, 2, 0, 0, TimeSpan.FromHours(-8));
        public DateTimeOffset Get() => Now;
    }

    // ---------------------------------------------------------------- masking

    [Fact]
    public void SerializerDropsForbiddenKeysAndScrubsFreeText()
    {
        var e = new EventRecord("card", "card_insert")
            .With("cab", EventIds.Cab(SerialA))
            .With("access_code", AccessCode).With("chipId", ChipId).With("pcb_serial", SerialA).With("tagSecret", Secret)
            .With("pilotId", 8000111u).With("ip", IpA)                     // raw IP under a wrong key is still scrubbed
            .With("note", $"from {IpB} access_code={AccessCode} ChipId: {ChipId} /tag/invites/ABCD2345");
        var line = Json(e);
        AssertNoSecrets(new[] { line });
        Assert.Contains("\"ev\":\"card_insert\"", line);
        Assert.Contains("\"v\":1", line);
        Assert.Contains(EventIds.Ip(IpB)!, line);
        Assert.Contains("AB******", line);
    }

    [Fact]
    public void CabKeyIsStableShortAndNotTheSerial()
    {
        var a = EventIds.Cab(SerialA)!;
        Assert.Equal(a, EventIds.Cab(" " + SerialA.ToLowerInvariant() + " "));
        Assert.Matches("^c[0-9a-f]{8}$", a);
        Assert.NotEqual(a, EventIds.Cab(SerialB));
        Assert.Null(EventIds.Cab(""));
        // the launcher computes the same key from the profile's serial: pin the algorithm
        Assert.Equal("c" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("exvs2-ev1|cab|" + SerialA)))[..8].ToLowerInvariant(), a);
    }

    [Fact]
    public void IpKeyIsSaltedHash()
    {
        var before = EventIds.Ip(IpA)!;
        Assert.Matches("^i[0-9a-f]{8}$", before);
        Assert.Equal(before, EventIds.Ip("::ffff:" + IpA));
        Assert.Null(EventIds.Ip("0.0.0.0"));
        EventIds.SetIpSalt(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 });
        var other = EventIds.Ip(IpA);
        Assert.NotEqual(before, other);
        Assert.DoesNotContain("203", other);
    }

    [Fact]
    public void MatchIdAndBootId()
    {
        Assert.Equal("m-t3k9qa-17", EventIds.MatchId("t3k9qa", 17));
        Assert.Null(EventIds.MatchId(null, 17));
        Assert.Null(EventIds.MatchId("t3k9qa", 0));
        var boot = EventIds.NewBootId(DateTimeOffset.FromUnixTimeSeconds(1794730093));
        Assert.True(EventIds.IsBootId(boot));
        Assert.False(EventIds.IsBootId("Bad Id"));
        Assert.Equal("http://mm.example:28090/status", MatchmakerBootId.StatusUrlFor("http://mm.example:28090/match"));
        Assert.Equal("http://mm.example/status", MatchmakerBootId.StatusUrlFor("mm.example/match"));
        Assert.Null(MatchmakerBootId.StatusUrlFor(""));
        Assert.Equal("t3k9qa", MatchmakerBootId.ParseBoot("{\"service\":\"exvs2-matchmaking\",\"boot\":\"t3k9qa\"}"));
        Assert.Null(MatchmakerBootId.ParseBoot("{\"service\":\"exvs2-matchmaking\"}"));     // older matchmaker
        Assert.Null(MatchmakerBootId.ParseBoot("{\"boot\":\"<script>\"}"));
    }

    [Fact]
    public void StatusReplyCarriesBootOnlyWhenSet()
    {
        var withBoot = new MatchmakerStatus(_ => new Matchmaker.StatusCounts(1, 0, 0, 0), () => 0) { Boot = "t3k9qa" }.Get();
        Assert.Contains("\"boot\":\"t3k9qa\"", JsonSerializer.Serialize(withBoot));
        var without = new MatchmakerStatus(_ => new Matchmaker.StatusCounts(1, 0, 0, 0), () => 0).Get();
        Assert.DoesNotContain("boot", JsonSerializer.Serialize(without));
    }

    // ---------------------------------------------------------------- matchmaker events

    [Fact]
    public void MatchmakerEmitsQueueRoomAndFetchEventsWithTheMatchId()
    {
        var sink = new ListEventSink();
        var mm = NewMm(sink);
        var a = Entry(1310, SerialA, IpA, 8000111);
        var b = Entry(1314, SerialB, IpB, 8000222, apply: 9);
        mm.Entry(a, 0, IpA);
        mm.Entry(b, 1, IpB);
        var room = mm.Check(1310, 2, IpA).Room!;
        mm.Check(1314, 3, IpB);
        mm.Check(1314, 4, IpB);   // a repeated poll is not a second match_found

        var evs = sink.Snapshot();
        var names = evs.Select(e => e.Ev).ToList();
        Assert.Equal(2, names.Count(n => n == "queue_start"));
        Assert.Single(evs, e => e.Ev == "room_created");
        Assert.Equal(2, names.Count(n => n == "match_found"));
        Assert.Equal(2, names.Count(n => n == "load_start"));
        var match = "m-t3k9qa-" + room.RoomId;
        Assert.All(evs.Where(e => e.Ev is "room_created" or "match_found" or "load_start"), e => Assert.Equal(match, e.Get("match")));
        var found = evs.Where(e => e.Ev == "match_found").ToList();
        Assert.Equal(EventIds.Cab(SerialA), found[0].Get("cab"));
        Assert.Equal(6u, found[0].Get("apply"));
        Assert.Equal(9u, found[1].Get("apply"));
        Assert.Equal(EventIds.Ip(IpA), evs.First(e => e.Ev == "queue_start").Get("ip"));
        AssertNoSecrets(evs.Select(Json));
    }

    [Fact]
    public void QueueStopAndRoomEndAndDisconnectFromTheMatchmaker()
    {
        var sink = new ListEventSink();
        var mm = NewMm(sink);
        mm.Entry(Entry(1400, SerialA, IpA, 8000111, world: 23), 0, IpA);
        mm.Cancel(1400, 5, 6, IpA);
        Assert.Contains(sink.Snapshot(), e => e.Ev == "queue_stop" && ((string)e.Get("reason")!).Contains("cancelled"));

        mm.Entry(Entry(1310, SerialA, IpA, 8000111, apply: 7), 10, IpA);
        mm.Entry(Entry(1314, SerialB, IpB, 8000222), 11, IpB);
        var room = mm.Check(1310, 12, IpA).Room!;
        mm.Check(1314, 12, IpB);
        mm.Cancel(1314, 20, 6, IpB);                       // cancel after the match = drop while loading
        mm.Entry(Entry(1310, SerialA, IpA, 8000111, apply: 8), 200, IpA);   // normal re-entry after results
        var evs = sink.Snapshot();
        var ended = evs.Where(e => e.Ev == "room_ended").ToList();
        Assert.Equal(2, ended.Count);
        Assert.Contains(ended, e => (string)e.Get("reason")! == "cancel-after-match");
        Assert.Contains(ended, e => (string)e.Get("reason")! == "reentry");
        var drop = Assert.Single(evs, e => e.Ev == "disconnect");
        Assert.Equal("m-t3k9qa-" + room.RoomId, drop.Get("match"));
        Assert.Equal(EventIds.Cab(SerialB), drop.Get("cab"));
        AssertNoSecrets(evs.Select(Json));
    }

    [Fact]
    public void RoomNotFetchedInTimeIsAGapWarning()
    {
        var sink = new ListEventSink();
        var mm = NewMm(sink);
        mm.Entry(Entry(1310, SerialA, IpA, 8000111), 0, IpA);
        mm.Entry(Entry(1314, SerialB, IpB, 8000222), 1, IpB);
        mm.Check(1310, 2, IpA);
        mm.Check(1310, 15, IpA);   // node 1314 never polls again
        var w = Assert.Single(sink.Snapshot(), e => e.Ev == "gap_warning");
        Assert.Equal("fetch", w.Get("stage"));
        Assert.Equal(EventIds.Cab(SerialB), w.Get("cab"));
    }

    [Fact]
    public void NoSinkMeansNoEventsAndSameMatching()
    {
        var mm = new Matchmaker(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1) { StaleAfter = 1e6 };
        mm.Entry(Entry(1310, SerialA, IpA, 8000111), 0, IpA);
        mm.Entry(Entry(1314, SerialB, IpB, 8000222), 1, IpB);
        Assert.NotNull(mm.Check(1310, 2, IpA).Room);
    }

    // ---------------------------------------------------------------- card server events

    [Fact]
    public void CardServerEmitsStagesWithTheSharedMatchIdAndNoSecrets()
    {
        var sink = new ListEventSink();
        var clock = new Clock();
        var t = new CardEventTracker(sink, now: clock.Get) { MatchmakerBoot = () => "t3k9qa" };
        var ok = new G.Response { Error = G.Error.Success };
        t.Observe(LoadCard(SerialA), ok);
        clock.Now = clock.Now.AddSeconds(60);
        t.Observe(CheckComm(SerialA, 6), ok);
        clock.Now = clock.Now.AddSeconds(15);
        t.Observe(BattleLog(SerialA), ok);
        clock.Now = clock.Now.AddSeconds(150);
        t.Observe(Result(SerialA, 17), ok);
        var evs = sink.Snapshot();
        Assert.Equal(new[] { "card_insert", "peer_connect", "load_end", "battle_start", "result_saved" }, evs.Select(e => e.Ev));
        Assert.All(evs, e => Assert.Equal(EventIds.Cab(SerialA), e.Get("cab")));
        var pc = evs[1];
        Assert.Equal(true, pc.Get("ok"));
        Assert.Equal(42L, pc.Get("search_s"));
        Assert.Equal(16u, pc.Get("rtt_max"));
        Assert.Equal(15.0, (double)evs[2].Get("load_s")!, 1);
        var res = evs[4];
        Assert.Equal("m-t3k9qa-17", res.Get("match"));
        Assert.Equal(17u, Convert.ToUInt32(res.Get("room")));
        Assert.Equal(6u, res.Get("apply"));
        AssertNoSecrets(evs.Select(Json));
    }

    [Fact]
    public void CardServerFlagsLoadingAndResultsGapsOnce()
    {
        var sink = new ListEventSink();
        var clock = new Clock();
        var t = new CardEventTracker(sink, new GapThresholds { LoadingSeconds = 20, ResultsSeconds = 60 }, clock.Get);
        var ok = new G.Response { Error = G.Error.Success };
        t.Observe(CheckComm(SerialA, 6), ok);
        clock.Now = clock.Now.AddSeconds(19);
        t.Sweep();
        Assert.DoesNotContain(sink.Snapshot(), e => e.Ev == "gap_warning");
        clock.Now = clock.Now.AddSeconds(5);
        t.Sweep();
        t.Sweep();
        var w = Assert.Single(sink.Snapshot(), e => e.Ev == "gap_warning");
        Assert.Equal("loading", w.Get("stage"));
        Assert.True((double)w.Get("waited_s")! >= 24);
        t.Observe(BattleLog(SerialA), ok);
        t.Observe(Result(SerialA, 3), ok);
        clock.Now = clock.Now.AddSeconds(61);
        t.Sweep();
        Assert.Contains(sink.Snapshot(), e => e.Ev == "gap_warning" && (string)e.Get("stage")! == "results");
        // without a boot id the result carries the room only
        Assert.Null(sink.Snapshot().First(e => e.Ev == "result_saved").Get("match"));
    }

    [Fact]
    public void CardServerReportsDrops()
    {
        var sink = new ListEventSink();
        var t = new CardEventTracker(sink) { MatchmakerBoot = () => "t3k9qa" };
        var ok = new G.Response { Error = G.Error.Success };
        t.Observe(CheckComm(SerialA, 6, G.UdpHpResultType.UdphpFailTimeout), ok);
        var udp = Assert.Single(sink.Snapshot(), e => e.Ev == "disconnect");
        Assert.Equal("udp-fail-timeout", udp.Get("reason"));
        Assert.Equal("connect", udp.Get("stage"));

        var f = Game(G.MethodType.MthdSaveFailedBattleLogOn, SerialA);
        f.save_failed_battle_log_on = new G.Request.SaveFailedBattleLogOn { RoomId = 21, MyFaultFlag = false, PilotId = 8000111, LocId = "JPN0JPN1" };
        t.Observe(f, new G.Response { Error = G.Error.ErrServer });
        var failed = sink.Snapshot().Last();
        Assert.Equal("disconnect", failed.Ev);
        Assert.Equal("m-t3k9qa-21", failed.Get("match"));
        Assert.Equal(false, failed.Get("my_fault"));
        AssertNoSecrets(sink.Snapshot().Select(Json));
    }

    [Fact]
    public void TrackerNeverThrowsOnOddRequests()
    {
        var t = new CardEventTracker(new ListEventSink());
        t.Observe(null, null);
        t.Observe(new G.Request { Type = G.MethodType.MthdCheckCommunication, PcbSerial = SerialA }, null);   // no body
        t.Observe(new G.Request { Type = G.MethodType.MthdSaveVsmOnResult, PcbSerial = SerialA }, null);
        t.Observe(new G.Request { Type = G.MethodType.MthdLoadCard }, null);                                   // no serial
    }

    // ---------------------------------------------------------------- writer

    private static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "exvs2-ev-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return d;
    }

    [Fact]
    public async Task WriterAppendsJsonLinesAndRotatesDaily()
    {
        var dir = TempDir();
        var clock = new Clock();
        using (var w = new EventLogWriter(new EventLogOptions { Directory = dir }, clock.Get))
        {
            w.Emit(new EventRecord("card", "card_insert").With("cab", "c00000001"));
            await w.FlushAsync();
            clock.Now = clock.Now.AddDays(1);
            w.Emit(new EventRecord("card", "card_insert").With("cab", "c00000002"));
            await w.FlushAsync();
            Assert.Equal(2, w.Written);
        }
        var files = Directory.GetFiles(dir, "events-*.jsonl").Select(Path.GetFileName).OrderBy(x => x).ToList();
        Assert.Equal(new[] { "events-20261117.jsonl", "events-20261118.jsonl" }, files);
        var line = File.ReadAllLines(Path.Combine(dir, files[0]!)).Single();
        Assert.StartsWith("{\"v\":1,\"ts\":\"2026-11-17T02:00:00.000-08:00\",\"src\":\"card\",\"ev\":\"card_insert\"", line);
        Assert.True(File.Exists(Path.Combine(dir, ".salt")));
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task WriterDeletesFilesPastRetentionAndOverTheSizeCap()
    {
        var dir = TempDir();
        for (var d = 1; d <= 20; d++)
            File.WriteAllText(Path.Combine(dir, $"events-202611{d:00}.jsonl"), new string('x', 100_000) + "\n");
        var clock = new Clock();   // 2026-11-17
        using (var w = new EventLogWriter(new EventLogOptions { Directory = dir, RetentionDays = 14, MaxTotalBytes = 1_000_000 }, clock.Get))
        {
            w.Emit(new EventRecord("mm", "queue_start"));
            await w.FlushAsync();
        }
        var names = Directory.GetFiles(dir, "events-*.jsonl").Select(Path.GetFileName).OrderBy(x => x).ToList();
        Assert.DoesNotContain("events-20261103.jsonl", names);          // older than 14 days
        Assert.Contains("events-20261117.jsonl", names);
        Assert.True(Directory.GetFiles(dir, "events-*.jsonl").Sum(f => new FileInfo(f).Length) <= 1_000_000);
        Assert.Contains("events-20261116.jsonl", names);                 // newest kept, oldest went first
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task WriterRollsToANewPartWhenOneDayIsTooBig()
    {
        var dir = TempDir();
        var clock = new Clock();
        using (var w = new EventLogWriter(new EventLogOptions { Directory = dir, MaxTotalBytes = 400_000 }, clock.Get))
        {
            var big = new string('a', 250);
            for (var i = 0; i < 2000; i++) w.Emit(new EventRecord("mm", "queue_start").With("world", big));
            await w.FlushAsync();
        }
        var names = Directory.GetFiles(dir, "events-*.jsonl").Select(Path.GetFileName).ToList();
        Assert.Contains(names, n => n!.StartsWith("events-20261117-0"));
        Assert.True(Directory.GetFiles(dir, "events-*.jsonl").Sum(f => new FileInfo(f).Length) <= 400_000 + 110_000);
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task FullQueueDropsInsteadOfBlockingAndReportsIt()
    {
        var dir = TempDir();
        using (var w = new EventLogWriter(new EventLogOptions { Directory = dir, QueueCapacity = 100 }))
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < 200_000; i++) w.Emit(new EventRecord("mm", "queue_start").With("node", (uint)i));
            sw.Stop();
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "Emit must not wait for the disk");
            await w.FlushAsync();
            Assert.Equal(200_000, w.Accepted + w.Dropped);
            Assert.True(w.Written >= w.Accepted, $"written {w.Written} accepted {w.Accepted} dropped {w.Dropped}");
        }
        var all = Directory.GetFiles(dir, "events-*.jsonl").SelectMany(File.ReadAllLines).ToList();
        if (all.Count < 200_000) Assert.Contains(all, l => l.Contains("\"ev\":\"log_dropped\""));
        Directory.Delete(dir, true);
    }

    // ---------------------------------------------------------------- timeline

    [Fact]
    public void TimelineJoinsMatchmakerAndCardServerEventsAndFlagsTheLoadingGap()
    {
        var mmSink = new ListEventSink();
        var cardSink = new ListEventSink();
        var mm = NewMm(mmSink);
        var clock = new Clock();
        var card = new CardEventTracker(cardSink, now: clock.Get) { MatchmakerBoot = () => mm.BootId };
        var ok = new G.Response { Error = G.Error.Success };

        mmSink.Emit(new EventRecord("x", "noise") { At = clock.Now });
        // matchmaker events get wall times from the sink; pin them to the fake clock instead
        void MmAt(double s, Action a) { var n = mmSink.Events.Count; a(); foreach (var e in mmSink.Snapshot().Skip(n)) e.At = clock.Now.AddSeconds(s); }
        MmAt(0, () => mm.Entry(Entry(1310, SerialA, IpA, 8000111), 0, IpA));
        MmAt(1, () => mm.Entry(Entry(1314, SerialB, IpB, 8000222, apply: 9), 1, IpB));
        MmAt(2, () => mm.Check(1310, 2, IpA));
        MmAt(3, () => mm.Check(1314, 3, IpB));
        var match = "m-" + mm.BootId + "-1";

        clock.Now = clock.Now.AddSeconds(22);
        card.Observe(CheckComm(SerialA, 6), ok);
        card.Observe(CheckComm(SerialB, 9, otherSerial: SerialA), ok);
        clock.Now = clock.Now.AddSeconds(16);
        card.Observe(BattleLog(SerialA), ok);
        clock.Now = clock.Now.AddSeconds(14);        // cab B loads for 30 s
        card.Observe(BattleLog(SerialB), ok);
        clock.Now = clock.Now.AddSeconds(150);
        card.Observe(Result(SerialA, 1), ok);
        card.Observe(Result(SerialB, 1), ok);

        var lines = mmSink.Snapshot().Concat(cardSink.Snapshot()).Select(Json).ToList();
        var events = MatchTimeline.ParseLines(lines);
        var list = MatchTimeline.ListMatches(events);
        Assert.Equal(match, list.First().MatchId);
        var r = MatchTimeline.Build(events, match, new GapThresholds { LoadingSeconds = 20 });
        Assert.True(r.Found);
        Assert.Equal(2, r.Cabs.Count);
        var cabB = EventIds.Cab(SerialB)!;
        var bStages = r.Entries.Where(e => e.Cab == cabB).Select(e => e.Ev).ToList();
        // gap_warning = the card server's own live warning (loading over 20 s), logged when the next request came in
        Assert.Equal(new[] { "queue_start", "room_created", "match_found", "load_start", "peer_connect", "load_end", "battle_start", "gap_warning", "result_saved" }, bStages);
        var gap = Assert.Single(r.Gaps);
        Assert.Equal(cabB, gap.Cab);
        Assert.Equal("loading", gap.Stage);
        Assert.InRange(gap.Seconds, 29, 31);
        var text = MatchTimeline.Render(r);
        Assert.Contains("loading peer_connect -> battle_start took 30.0s (limit 20s)", text);
        AssertNoSecrets(new[] { text.Replace("\n", " ") }.Select(t => JsonSerializer.Serialize(new { t })));
    }

    [Fact]
    public void TimelineWorksFromCardServerEventsAlone()
    {
        var sink = new ListEventSink();
        var clock = new Clock();
        var card = new CardEventTracker(sink, now: clock.Get) { MatchmakerBoot = () => "t3k9qa" };
        var ok = new G.Response { Error = G.Error.Success };
        card.Observe(CheckComm(SerialA, 6), ok);
        clock.Now = clock.Now.AddSeconds(15);
        card.Observe(BattleLog(SerialA), ok);
        clock.Now = clock.Now.AddSeconds(150);
        card.Observe(Result(SerialA, 5), ok);
        var events = MatchTimeline.ParseLines(sink.Snapshot().Select(Json));
        var r = MatchTimeline.Build(events, "m-t3k9qa-5");
        Assert.Equal(new[] { "peer_connect", "load_end", "battle_start", "result_saved" }, r.Entries.Select(e => e.Ev));
        Assert.Empty(r.Gaps);
    }

    [Fact]
    public void TimelineParserSkipsJunk()
    {
        var events = MatchTimeline.ParseLines(new[] { "", "not json", "{\"v\":1}", "{\"ev\":\"x\",\"ts\":\"bad\"}",
            "{\"v\":1,\"ts\":\"2026-11-17T02:00:00.000-08:00\",\"src\":\"mm\",\"ev\":\"room_created\",\"match\":\"m-a-1\",\"room\":1}" });
        Assert.Single(events);
        Assert.False(MatchTimeline.Build(events, "m-zz-9").Found);
    }

    [Fact]
    public void QueueStart_LogsCustomRoomId_OnlyInTagWorlds()
    {
        var sink = new ListEventSink();
        var mm = NewMm(sink);
        var room = Entry(301, SerialA, IpA, 8000111, world: 6);
        room.Myplayer.Parameters[1].parameter = 42;
        mm.Entry(room, 0);
        var casual = Entry(302, SerialB, IpB, 8000222, world: 20);
        casual.Myplayer.Parameters[1].parameter = 5;
        mm.Entry(casual, 0);
        var starts = sink.Snapshot().Where(e => e.Ev == EventNames.QueueStart).ToList();
        Assert.Equal(2, starts.Count);
        Assert.Equal(42L, starts[0].Get("custom_room"));
        Assert.Null(starts[1].Get("custom_room"));
        Assert.True(Matchmaker.IsCustomRoomWorld(26));
        Assert.False(Matchmaker.IsCustomRoomWorld(5));
    }
}
