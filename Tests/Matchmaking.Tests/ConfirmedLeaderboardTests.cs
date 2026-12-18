using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>
/// [2026-11-23 confirmed leaderboard] A match reaches the boards only after every human cab in it reported the same
/// result; once per (match, player); withheld matches and existing board numbers are never changed.
/// </summary>
public sealed class ConfirmedLeaderboardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "conflb-tests-" + Guid.NewGuid().ToString("n"));
    private readonly FedKey _key = FedKey.Create();
    private double _offset;
    private readonly DateTimeOffset _t0 = DateTimeOffset.UtcNow;
    private DateTimeOffset Utc() => _t0.AddSeconds(_offset);
    private const string Peer = "srv1-peerpeerpeerpeerpe";
    private const uint Srv = 7;   // card server id of this server's cards (wire prefix 7_000_000)

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string P(string name) => Path.Combine(_root, name);

    private static FedMatchLogConfigurations Cfg(double windowHours = 1) => new() { Enabled = true, ClaimWindowHours = windowHours };

    private ConfirmedLeaderboard Ledger(bool cross = true, bool local = true, string name = "ledger.json") =>
        new(P(name), new ConfirmedLeaderboard.Options { RequireCross = cross, RequireLocal = local, PendingSeconds = 2 * 3600 }, Utc);

    private FedResultWatch Watch(ConfirmedLeaderboard? ledger, FedMatchLogConfigurations? cfg = null, string name = "log")
    {
        var c = cfg ?? Cfg();
        var w = new FedResultWatch(new FedMatchLog(P(name), _key, c, Utc), _key, c, Utc)
        {
            HostOfRoom = r => Matchmaker.IsFedRoomId(r) ? _key.ServerId : null, Ledger = ledger, WatchLocalRooms = true,
        };
        return w;
    }

    private LeaderboardStore Store(ConfirmedLeaderboard? gate = null, string name = "lb.json") =>
        new(P(name)) { MinMatches = 1, MinSubmitInterval = TimeSpan.Zero, UtcNow = () => Utc().UtcDateTime, Gate = gate };

    private static string Key(uint pilot) => (pilot.ToString("x") + new string('a', 32))[..32];
    private static LeaderboardRowRef Row(uint pilot, string board = LeaderboardBoards.Mix) => new(Srv, Key(pilot), board);

    private long _gen = 1;
    /// <summary>A full snapshot from card server 7 with these Mix totals per pilot.</summary>
    private LeaderboardSubmitResult Snap(LeaderboardStore s, params (uint Pilot, uint W, uint L)[] cards) => s.Submit(new LeaderboardSubmission
    {
        ServerId = Srv, GeneratedUnixMs = Utc().ToUnixTimeMilliseconds() + _gen++, Full = true,
        Entries = cards.Select(c => new LeaderboardEntryIn { Key = Key(c.Pilot), Name = "P" + c.Pilot, Mix = new LeaderboardStats { Wins = c.W, Losses = c.L } }).ToList(),
    });

    private static (uint W, uint L)? Shown(LeaderboardStore s, uint pilot) =>
        s.Board(LeaderboardBoards.Mix, 100, 1).Rows.Where(r => r.Name == "P" + pilot).Select(r => ((uint W, uint L)?)(r.Wins, r.Losses)).FirstOrDefault();

    private static uint LocalRoom(uint seq) => seq;   // a room this matchmaker made (no fed bit)
    private static uint FedRoom(uint seq) => 0x80000000u | (7u << 19) | seq;

    /// <summary>A 2v2 record: team 0 = a, b; team 1 = c, d (gids "home/pilot").</summary>
    private JsonObject Record(uint room, string scope, params (string Home, uint Pilot, uint Team)[] seats) => Record(room, scope, 23, seats);
    private JsonObject Record(uint room, string scope, int world, params (string Home, uint Pilot, uint Team)[] seats) => new()
    {
        ["type"] = "exvs2.match-record", ["v"] = 1, ["matchId"] = $"{_key.ServerId}/{(scope == "local" ? "Lboot" : "x")}/{room}", ["host"] = _key.ServerId,
        ["scope"] = scope, ["roomId"] = room, ["world"] = world, ["mode"] = world == 23 ? "mix" : "2on2", ["committedAt"] = Utc().ToUnixTimeSeconds(),
        ["sides"] = new JsonArray(seats.GroupBy(s => s.Team).OrderBy(g => g.Key).Select(g => (JsonNode)new JsonObject
        {
            ["team"] = g.Key, ["gids"] = new JsonArray(g.Select(x => (JsonNode)JsonValue.Create($"{x.Home}/{x.Pilot}")!).ToArray()),
        }).ToArray()),
    };

    private JsonObject PeerClaim(uint room, uint pilot, string outcome) => new()
    {
        ["type"] = "exvs2.result-claim", ["v"] = 1, ["by"] = Peer, ["host"] = _key.ServerId, ["roomId"] = room, ["matchId"] = "",
        ["gid"] = $"{Peer}/{pilot}", ["outcome"] = outcome, ["resultHash"] = "", ["at"] = Utc().ToUnixTimeSeconds(), ["sig"] = "x",
    };

    private (string, uint, uint)[] Four(uint a = 7_000_001) =>
        new[] { (_key.ServerId, a, 0u), (_key.ServerId, a + 1, 0u), (_key.ServerId, a + 2, 1u), (_key.ServerId, a + 3, 1u) };

    /// <summary>Gate on over boards where the four pilots already have 10-10 (grandfathered).</summary>
    private (ConfirmedLeaderboard L, LeaderboardStore S, FedResultWatch W) Setup(bool cross = true, bool local = true)
    {
        var raw = Store();
        Snap(raw, (7_000_001, 10, 10), (7_000_002, 10, 10), (7_000_003, 10, 10), (7_000_004, 10, 10));
        var l = Ledger(cross, local);
        Assert.True(l.Activate(raw.RawRows()));
        raw.Gate = l;
        return (l, raw, Watch(l));
    }

    // ---------------- [2026-11-23 fed-release] the row from the pilot id (older card servers send no lbKey) ----------------

    /// <summary>A full snapshot from card server 7 that also names each card's pilot id (as LeaderboardSnapshotBuilder now does).</summary>
    private LeaderboardSubmitResult SnapP(LeaderboardStore s, params (uint Pilot, uint W, uint L)[] cards) => s.Submit(new LeaderboardSubmission
    {
        ServerId = Srv, GeneratedUnixMs = Utc().ToUnixTimeMilliseconds() + _gen++, Full = true,
        Entries = cards.Select(c => new LeaderboardEntryIn { Key = Key(c.Pilot), PilotId = c.Pilot, Name = "P" + c.Pilot, Mix = new LeaderboardStats { Wins = c.W, Losses = c.L } }).ToList(),
    });

    private (ConfirmedLeaderboard L, LeaderboardStore S, FedResultWatch W) SetupP()
    {
        var raw = Store();
        SnapP(raw, (7_000_001, 10, 10), (7_000_002, 10, 10), (7_000_003, 10, 10), (7_000_004, 10, 10));
        var l = Ledger();
        Assert.True(l.Activate(raw.RawRows()));
        raw.Gate = l;
        l.RowOfPilot = raw.RowOfPilot;
        return (l, raw, Watch(l));
    }

    [Fact]
    public void OlderCardServer_ClaimWithNoLbKey_StillMovesTheRightRow_FromThePilotId_BoardFromTheWorld()
    {
        var (l, s, w) = SetupP();
        var room = LocalRoom(61);
        w.OnRecord(Record(room, "local", Four()));   // world 23 = mix
        foreach (var (p, o) in new[] { (7_000_001u, FedOutcome.Win), (7_000_002u, FedOutcome.Win), (7_000_003u, FedOutcome.Loss), (7_000_004u, FedOutcome.Loss) })
            w.OnLocalResult(p, room, o, "", "card-server", row: null);   // what a card server without lbKey sends
        w.Pump();
        SnapP(s, (7_000_001, 11, 10), (7_000_002, 11, 10), (7_000_003, 10, 11), (7_000_004, 10, 11));
        Assert.Equal(1, w.VerifiedCount);
        Assert.Equal((11u, 10u), Shown(s, 7_000_001));
        Assert.Equal((10u, 11u), Shown(s, 7_000_004));
        Assert.Equal(4, l.RowsFromPilot);
    }

    [Fact]
    public void NewerCardServer_ClaimWithLbKey_MovesTheRow_AndALbKeyForAnotherCardIsOverriddenByThePilotIndex()
    {
        var (l, s, w) = SetupP();
        var room = LocalRoom(62);
        w.OnRecord(Record(room, "local", Four()));
        w.OnLocalResult(7_000_001, room, FedOutcome.Win, "", "card-server", Row(7_000_001));   // its own key: kept
        w.OnLocalResult(7_000_002, room, FedOutcome.Win, "", "card-server", Row(7_000_004));   // someone else's key: ignored
        w.OnLocalResult(7_000_003, room, FedOutcome.Loss, "", "card-server", Row(7_000_003));
        w.OnLocalResult(7_000_004, room, FedOutcome.Loss, "", "card-server", Row(7_000_004));
        w.Pump();
        SnapP(s, (7_000_001, 11, 10), (7_000_002, 11, 10), (7_000_003, 10, 11), (7_000_004, 10, 11));
        Assert.Equal((11u, 10u), Shown(s, 7_000_001));
        Assert.Equal((11u, 10u), Shown(s, 7_000_002));   // its own row moved, not pilot 4's
        Assert.Equal((10u, 11u), Shown(s, 7_000_004));   // pilot 4: one loss, not a stolen win
        Assert.Equal(1, l.RowsOverridden);
        Assert.Equal(0, l.RowsFromPilot);
    }

    [Fact]
    public void PilotIdInASnapshot_IsOnlyTakenWithTheSubmittersOwnPrefix_AndNeverShown()
    {
        var s = Store();
        s.Submit(new LeaderboardSubmission
        {
            ServerId = Srv, GeneratedUnixMs = Utc().ToUnixTimeMilliseconds() + _gen++, Full = true,
            Entries = new()
            {
                new LeaderboardEntryIn { Key = Key(7_000_001), PilotId = 7_000_001, Name = "mine", Mix = new LeaderboardStats { Wins = 1 } },
                new LeaderboardEntryIn { Key = Key(9_000_001), PilotId = 9_000_001, Name = "claims a server-9 pilot", Mix = new LeaderboardStats { Wins = 1 } },
                new LeaderboardEntryIn { Key = Key(5), PilotId = 5, Name = "unprefixed", Mix = new LeaderboardStats { Wins = 1 } },
            },
        });
        Assert.Equal((Srv, Key(7_000_001)), s.RowOfPilot(7_000_001));
        Assert.Null(s.RowOfPilot(9_000_001));
        Assert.Null(s.RowOfPilot(5));
        // [2026-12-17 friend id] the board shows the player's Friend ID; only the submitter's own prefix was taken
        Assert.Equal(7_000_001u, s.Board(LeaderboardBoards.Mix, 100, 1).Rows.Single(r => r.Name == "mine").PilotId);
        Assert.All(s.Board(LeaderboardBoards.Mix, 100, 1).Rows.Where(r => r.Name != "mine"), r => Assert.Equal(0u, r.PilotId));
        // survives a restart (kept in the state file)
        Assert.Equal((Srv, Key(7_000_001)), Store().RowOfPilot(7_000_001));
    }

    [Fact]
    public void SnapshotThatArrivesAfterTheClaim_StillFindsTheRowAtTheDecision()
    {
        var raw = Store();
        Snap(raw, (7_000_001, 10, 10), (7_000_002, 10, 10), (7_000_003, 10, 10), (7_000_004, 10, 10));   // no pilot ids yet
        var l = Ledger();
        Assert.True(l.Activate(raw.RawRows()));
        raw.Gate = l;
        l.RowOfPilot = raw.RowOfPilot;
        var w = Watch(l);
        var room = LocalRoom(63);
        w.OnRecord(Record(room, "local", Four()));
        w.OnLocalResult(7_000_001, room, FedOutcome.Win, "", "card-server");
        w.OnLocalResult(7_000_002, room, FedOutcome.Win, "", "card-server");
        w.OnLocalResult(7_000_003, room, FedOutcome.Loss, "", "card-server");
        w.Pump();
        SnapP(raw, (7_000_001, 11, 10), (7_000_002, 11, 10), (7_000_003, 10, 11), (7_000_004, 10, 11));   // the updated card server
        w.OnLocalResult(7_000_004, room, FedOutcome.Loss, "", "card-server");
        w.Pump();
        Assert.Equal((11u, 10u), Shown(raw, 7_000_001));
        Assert.Equal((10u, 11u), Shown(raw, 7_000_004));
    }

    // ---------------- all four cabs ----------------

    [Fact]
    public void AllFourCabsAgree_PublishesOnce_ForEveryPlayer()
    {
        var (l, s, w) = Setup();
        var room = LocalRoom(41);
        w.OnRecord(Record(room, "local", Four()));
        w.OnLocalResult(7_000_001, room, FedOutcome.Win, "", "local", Row(7_000_001));
        w.OnLocalResult(7_000_002, room, FedOutcome.Win, "", "card-server", Row(7_000_002));
        w.OnLocalResult(7_000_003, room, FedOutcome.Loss, "", "card-server", Row(7_000_003));
        w.Pump();
        // three of four: pending, nothing new on the boards even though the cards already count it
        Snap(s, (7_000_001, 11, 10), (7_000_002, 11, 10), (7_000_003, 10, 11), (7_000_004, 10, 11));
        Assert.Equal((10u, 10u), Shown(s, 7_000_001));
        Assert.Equal(3, l.PendingCount);
        w.OnLocalResult(7_000_004, room, FedOutcome.Loss, "", "card-server", Row(7_000_004));
        w.Pump();
        Assert.Equal(1, w.VerifiedCount);
        Assert.Equal(4, l.PublishedCount);
        Assert.Equal((11u, 10u), Shown(s, 7_000_001));
        Assert.Equal((11u, 10u), Shown(s, 7_000_002));
        Assert.Equal((10u, 11u), Shown(s, 7_000_003));
        Assert.Equal((10u, 11u), Shown(s, 7_000_004));
        // retries of every kind change nothing: the same claims again, more pumps, the same snapshot again
        foreach (var p in new uint[] { 7_000_001, 7_000_002 }) w.OnLocalResult(p, room, FedOutcome.Win, "", "local", Row(p));
        w.Pump(); w.Pump();
        Snap(s, (7_000_001, 11, 10), (7_000_002, 11, 10), (7_000_003, 10, 11), (7_000_004, 10, 11));
        Assert.Equal(4, l.PublishedCount);
        Assert.Equal((11u, 10u), Shown(s, 7_000_001));
        Assert.Equal(0, l.PendingCount);
    }

    [Fact]
    public void OneCabNeverClaims_WholeMatchWithheld_AfterTheWindow()
    {
        var (l, s, w) = Setup();
        var room = LocalRoom(42);
        w.OnRecord(Record(room, "local", Four()));
        w.OnLocalResult(7_000_001, room, FedOutcome.Win, "", "local", Row(7_000_001));
        w.OnLocalResult(7_000_002, room, FedOutcome.Win, "", "local", Row(7_000_002));
        w.OnLocalResult(7_000_003, room, FedOutcome.Loss, "", "local", Row(7_000_003));
        w.Pump();
        Snap(s, (7_000_001, 11, 10), (7_000_002, 11, 10), (7_000_003, 10, 11), (7_000_004, 10, 10));
        _offset += 3601;   // the claim window (1 h) passes
        w.Pump();
        Assert.Equal(1, w.IncompleteCount);
        Assert.Equal(3, l.WithheldCount);
        Assert.Equal(0, l.PublishedCount);
        Assert.Equal(0, l.PendingCount);
        foreach (var p in new uint[] { 7_000_001, 7_000_002, 7_000_003, 7_000_004 }) Assert.Equal((10u, 10u), Shown(s, p));
        Assert.Equal(1, (long)l.StatusJson()["withheldReasons"]!["missing"]! / 3);
        // the late claim of the 4th cab can't bring the match back (decided once)
        w.OnLocalResult(7_000_004, room, FedOutcome.Loss, "", "local", Row(7_000_004));
        w.Pump();
        Assert.Equal(0, l.PublishedCount);
        // the next match counts normally: published numbers are baseline + confirmed, never the withheld one
        var next = LocalRoom(43);
        w.OnRecord(Record(next, "local", Four()));
        foreach (var (p, o) in new[] { (7_000_001u, FedOutcome.Win), (7_000_002u, FedOutcome.Win), (7_000_003u, FedOutcome.Loss), (7_000_004u, FedOutcome.Loss) })
            w.OnLocalResult(p, next, o, "", "local", Row(p));
        w.Pump();
        Snap(s, (7_000_001, 12, 10), (7_000_002, 12, 10), (7_000_003, 10, 12), (7_000_004, 10, 11));
        Assert.Equal((11u, 10u), Shown(s, 7_000_001));
        Assert.Equal((10u, 11u), Shown(s, 7_000_003));
        Assert.Equal((10u, 11u), Shown(s, 7_000_004));
    }

    [Theory]
    [InlineData("win")]    // a loser's cab says it won (both teams win)
    [InlineData("draw")]
    public void OneCabDisagrees_Withheld_ForEveryone(string bad)
    {
        var (l, s, w) = Setup();
        var room = LocalRoom(44);
        w.OnRecord(Record(room, "local", Four()));
        w.OnLocalResult(7_000_001, room, FedOutcome.Win, "", "local", Row(7_000_001));
        w.OnLocalResult(7_000_002, room, FedOutcome.Win, "", "local", Row(7_000_002));
        w.OnLocalResult(7_000_003, room, FedOutcome.Loss, "", "local", Row(7_000_003));
        w.OnLocalResult(7_000_004, room, bad, "", "local", Row(7_000_004));
        w.Pump();
        Assert.Equal(1, w.DisputedCount);
        Assert.Equal(4, l.WithheldCount);
        Snap(s, (7_000_001, 11, 10), (7_000_002, 11, 10), (7_000_003, 10, 11), (7_000_004, bad == "win" ? 11u : 10u, 10));
        foreach (var p in new uint[] { 7_000_001, 7_000_002, 7_000_003, 7_000_004 }) Assert.Equal((10u, 10u), Shown(s, p));
        Assert.Contains(((JsonObject)l.StatusJson()["withheldReasons"]!).Select(kv => kv.Key), k => k.StartsWith("mismatch:", StringComparison.Ordinal));
    }

    [Fact]
    public void CabsViewOfTheRoster_MustHaveEveryoneWhoPlayed()
    {
        var (l, _, w) = Setup();
        var room = LocalRoom(45);
        w.OnRecord(Record(room, "local", Four()));
        w.OnLocalResult(7_000_001, room, FedOutcome.Win, "", "local", Row(7_000_001), new uint[] { 7_000_002, 7_000_003, 7_000_004, 999 /* CPU / extra: ignored */ });
        w.OnLocalResult(7_000_002, room, FedOutcome.Win, "", "local", Row(7_000_002), new uint[] { 7_000_001, 7_000_003 });   // misses 7_000_004
        w.OnLocalResult(7_000_003, room, FedOutcome.Loss, "", "local", Row(7_000_003));
        w.OnLocalResult(7_000_004, room, FedOutcome.Loss, "", "local", Row(7_000_004));
        w.Pump();
        Assert.Equal(1, w.DisputedCount);
        Assert.Contains("roster-disagrees", w.StatusJson()["reasons"]!.AsObject().Select(kv => kv.Key));
        Assert.Equal(0, l.PublishedCount);
    }

    // ---------------- CPU seats and abandons ----------------

    [Fact]
    public void CpuSeats_AreNotInTheRecord_AndNeverNeedToClaim()
    {
        // humans-vs-CPU: the matchmaker's record lists the two humans only (see MatchmakerLocalRoom test)
        var (l, s, w) = Setup();
        var room = LocalRoom(46);
        w.OnRecord(Record(room, "local", (_key.ServerId, 7_000_001, 0), (_key.ServerId, 7_000_002, 0)));
        w.OnLocalResult(7_000_001, room, FedOutcome.Win, "", "local", Row(7_000_001));
        w.OnLocalResult(7_000_002, room, FedOutcome.Win, "", "local", Row(7_000_002));
        w.Pump();
        Assert.Equal(2, l.PublishedCount);
        Snap(s, (7_000_001, 11, 10), (7_000_002, 11, 10), (7_000_003, 10, 10), (7_000_004, 10, 10));
        Assert.Equal((11u, 10u), Shown(s, 7_000_001));
    }

    [Fact]
    public void Matchmaker_LocalRoomRecord_FourSolos_AllFourHumans()
    {
        var got = new List<Matchmaker.LocalRoomInfo>();
        var w = new FedWorld();
        var s = w.Add("solo", 7, mmTweak: m => { m.LocalRoomFormed = got.Add; });
        w.Start();
        var units = Enumerable.Range(0, 4).Select(_ => w.Enter(s, 23)).ToList();
        var room = w.Room(s, units[0].Node);
        Assert.NotNull(room);
        var info = Assert.Single(got);
        Assert.Equal(room!.RoomId, info.RoomId);
        Assert.Equal(units.Select(u => u.Am).OrderBy(x => x), info.Humans.Select(h => h.Am).OrderBy(x => x));
        Assert.Equal(2, info.Humans.Count(h => h.Team == 0));
        Assert.False(Matchmaker.IsFedRoomId(info.RoomId));
    }

    [Fact]
    public void Matchmaker_LocalRoomRecord_HumansVsCpu_ListsTheHumansOnly()
    {
        static nue.protocol.mms.Client Cl(uint node)
        {
            var c = new nue.protocol.mms.Client { NodeId = node, PcbSerial = $"P{node}", LocId = $"L{node}", PrefCode = 13, GlobalIpaddress = "203.0.113.1",
                NatMappingType = nue.protocol.mms.NatMappingType.NmEndpointIndependent, NatFilteringType = nue.protocol.mms.NatFilteringType.NfEndpointIndependent };
            c.Properties.Add(new nue.protocol.mms.Client.Property { PropertyId = 0, PropertyValue = "Y" });
            return c;
        }
        var mm = new Matchmaker(fillAfter: 5, allowPartial: true, softWait: 0, seed: 3, fillTimerMode: FillTimerMode.FromFirst)
            { StaleAfter = 1e6, HumansVsCpu = true, Realms = null };
        var got = new List<Matchmaker.LocalRoomInfo>();
        mm.LocalRoomFormed = got.Add;
        foreach (var n in new uint[] { 30000, 30008 })
        {
            mm.RegisterIssued(new[] { n, n + 1 });
            var e = new nue.protocol.mms.Request.EntryMatching
            {
                ApplyId = 1, Myclient = Cl(n), MatchingTimeout = 150, Myplayer = new nue.protocol.mms.Player { BanapassportAmId = 7_000_000 + n },
                World = new nue.protocol.mms.World { MuchaGameId = "GIB1", Version = 1, WorldId = 23 },
            };
            e.Myplayer.Parameters.Add(new nue.protocol.mms.Player.Parameter { AttributeId = 1, parameter = 0 });
            mm.Entry(e, 0);
        }
        var room = mm.Check(30000, 60).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Clients.Count);   // 2 humans + 2 CPU stand-ins
        var info = Assert.Single(got);
        Assert.Equal(new uint[] { 7_030_000, 7_030_008 }, info.Humans.Select(h => h.Am).OrderBy(x => x).ToArray());
        Assert.All(info.Humans, h => Assert.Equal(0u, h.Team));
    }

    [Fact]
    public void Abandon_TheCabThatDroppedStillClaims_OthersArePublished_ItsRowDoesNotMove()
    {
        var (l, s, w) = Setup();
        var room = LocalRoom(47);
        w.OnRecord(Record(room, "local", Four()));
        w.OnLocalResult(7_000_001, room, FedOutcome.Win, "", "local", Row(7_000_001));
        w.OnLocalResult(7_000_002, room, FedOutcome.Win, "", "local", Row(7_000_002));
        w.OnLocalResult(7_000_003, room, FedOutcome.Loss, "", "local", Row(7_000_003));
        w.OnLocalResult(7_000_004, room, FedOutcome.Abandon, "", "local", Row(7_000_004));   // dropped: its game saved nothing
        w.Pump();
        Assert.Equal(1, w.VerifiedCount);
        Assert.Equal(4, l.PublishedCount);
        Snap(s, (7_000_001, 11, 10), (7_000_002, 11, 10), (7_000_003, 10, 11), (7_000_004, 10, 10));
        Assert.Equal((11u, 10u), Shown(s, 7_000_001));
        Assert.Equal((10u, 11u), Shown(s, 7_000_003));
        Assert.Equal((10u, 10u), Shown(s, 7_000_004));
        // an abandon never hides what the others reported, but a team that reports both a win and a loss is still a mismatch
        var room2 = LocalRoom(48);
        w.OnRecord(Record(room2, "local", Four()));
        w.OnLocalResult(7_000_001, room2, FedOutcome.Win, "", "local", Row(7_000_001));
        w.OnLocalResult(7_000_002, room2, FedOutcome.Loss, "", "local", Row(7_000_002));
        w.OnLocalResult(7_000_003, room2, FedOutcome.Abandon, "", "local", Row(7_000_003));
        w.OnLocalResult(7_000_004, room2, FedOutcome.Loss, "", "local", Row(7_000_004));
        w.Pump();
        Assert.Equal(1, w.DisputedCount);
        Assert.Contains("team-disagrees", w.StatusJson()["reasons"]!.AsObject().Select(kv => kv.Key));
    }

    // ---------------- restarts, existing data, switches ----------------

    [Fact]
    public void Restart_OfWatchAndLedger_NeverDuplicatesOrResets()
    {
        var (l, s, w) = Setup();
        var room = LocalRoom(49);
        w.OnRecord(Record(room, "local", Four()));
        w.OnLocalResult(7_000_001, room, FedOutcome.Win, "", "local", Row(7_000_001));
        w.OnLocalResult(7_000_002, room, FedOutcome.Win, "", "local", Row(7_000_002));
        w.Pump();
        // restart mid-match: both reopened from disk
        var l2 = Ledger();
        Assert.False(l2.Activate(Array.Empty<(uint, string, string, LeaderboardStats)>()));   // never re-baselines
        Assert.Equal(2, l2.PendingCount);
        var w2 = Watch(l2);
        var s2 = Store(l2);
        w2.OnLocalResult(7_000_002, room, FedOutcome.Win, "", "local", Row(7_000_002));   // a retried claim after the restart
        w2.OnLocalResult(7_000_003, room, FedOutcome.Loss, "", "local", Row(7_000_003));
        w2.OnLocalResult(7_000_004, room, FedOutcome.Loss, "", "local", Row(7_000_004));
        w2.Pump();
        Assert.Equal(4, l2.PublishedCount);
        Snap(s2, (7_000_001, 11, 10), (7_000_002, 11, 10), (7_000_003, 10, 11), (7_000_004, 10, 11));
        Assert.Equal((11u, 10u), Shown(s2, 7_000_001));
        // another restart after the decision: the verdict is replayed into the ledger, which already has it
        var l3 = Ledger();
        var w3 = Watch(l3);
        w3.Pump(); w3.Pump();
        Assert.Equal(4, l3.PublishedCount);
        Assert.True(l3.DuplicateCount >= 4);
        var s3 = Store(l3);
        Snap(s3, (7_000_001, 11, 10), (7_000_002, 11, 10), (7_000_003, 10, 11), (7_000_004, 10, 11));
        Assert.Equal((11u, 10u), Shown(s3, 7_000_001));
        Assert.True(w3.Log.Verify().Ok);
    }

    [Fact]
    public void SwitchOn_ExistingBoardsUnchanged_StoredRowsStayRaw_SwitchOffShowsRawAgain()
    {
        var raw = Store();
        Snap(raw, (7_000_001, 40, 7), (7_000_002, 3, 9));
        var before = raw.Board(LeaderboardBoards.Mix, 100, 1).Rows.Select(r => (r.Name, r.Wins, r.Losses, r.Rank)).ToList();
        var fileBefore = File.ReadAllText(P("lb.json"));
        var l = Ledger();
        l.Activate(raw.RawRows());
        raw.Gate = l;
        Assert.Equal(before, raw.Board(LeaderboardBoards.Mix, 100, 1).Rows.Select(r => (r.Name, r.Wins, r.Losses, r.Rank)).ToList());
        Assert.Equal(fileBefore, File.ReadAllText(P("lb.json")));   // the state file is untouched by switching on
        // an unconfirmed match arrives in a snapshot: the store keeps the raw numbers, the board doesn't show them
        Snap(raw, (7_000_001, 41, 7), (7_000_002, 3, 9));
        Assert.Equal((40u, 7u), Shown(raw, 7_000_001));
        Assert.Equal(41u, raw.RawRows().Single(r => r.Key == Key(7_000_001)).Stats.Wins);
        // a store reopened without the gate (switched off) shows the card servers' numbers again
        var off = Store();
        Assert.Equal((41u, 7u), Shown(off, 7_000_001));
    }

    [Fact]
    public void NewCardAfterSwitchOn_StartsFromItsConfirmedMatches()
    {
        var (l, s, w) = Setup();
        var room = LocalRoom(50);
        w.OnRecord(Record(room, "local", (_key.ServerId, 7_000_009, 0), (_key.ServerId, 7_000_001, 1)));
        w.OnLocalResult(7_000_009, room, FedOutcome.Win, "", "local", Row(7_000_009));
        w.OnLocalResult(7_000_001, room, FedOutcome.Loss, "", "local", Row(7_000_001));
        w.Pump();
        Snap(s, (7_000_009, 25, 3), (7_000_001, 10, 11), (7_000_002, 10, 10), (7_000_003, 10, 10), (7_000_004, 10, 10));
        Assert.Equal((1u, 0u), Shown(s, 7_000_009));   // 24 unconfirmed older wins are not shown
        Assert.Equal((10u, 11u), Shown(s, 7_000_001));
    }

    [Fact]
    public void LocalGateOff_LocalMatchesCountOnTheCardServersWord_CrossStillGated()
    {
        var (l, s, w) = Setup(cross: true, local: false);
        var room = LocalRoom(51);
        w.OnLocalResult(7_000_001, room, FedOutcome.Win, "", "local", Row(7_000_001));
        w.Pump();
        Assert.Equal(1, l.PublishedCount);
        var fed = FedRoom(52);
        w.OnRecord(Record(fed, "cross", (_key.ServerId, 7_000_002, 0), (Peer, 9_000_001, 1)));
        w.OnLocalResult(7_000_002, fed, FedOutcome.Win, "", "local", Row(7_000_002));
        w.Pump();
        Assert.Equal(1, l.PendingCount);
        Snap(s, (7_000_001, 11, 10), (7_000_002, 11, 10), (7_000_003, 10, 10), (7_000_004, 10, 10));
        Assert.Equal((11u, 10u), Shown(s, 7_000_001));
        Assert.Equal((10u, 10u), Shown(s, 7_000_002));
        w.OnPeerClaim(PeerClaim(fed, 9_000_001, FedOutcome.Loss));
        w.Pump();
        Assert.Equal((11u, 10u), Shown(s, 7_000_002));
    }

    [Fact]
    public void ClassAndRate_FrozenWhileAMatchIsPending()
    {
        var raw = Store();
        raw.Submit(new LeaderboardSubmission { ServerId = Srv, GeneratedUnixMs = Utc().ToUnixTimeMilliseconds(), Entries =
            { new LeaderboardEntryIn { Key = Key(7_000_001), Name = "P7000001", ClassSolo = new LeaderboardStats { Wins = 5, Losses = 5, ClassId = 2, Grade = 3, Rate = 100 } } } });
        var l = Ledger();
        l.Activate(raw.RawRows());
        raw.Gate = l;
        var w = Watch(l);
        var room = LocalRoom(53);
        w.OnRecord(Record(room, "local", 13, (_key.ServerId, 7_000_001, 0), (_key.ServerId, 7_000_002, 1)));
        w.OnLocalResult(7_000_001, room, FedOutcome.Win, "", "local", Row(7_000_001, LeaderboardBoards.ClassSolo));
        w.Pump();
        raw.Submit(new LeaderboardSubmission { ServerId = Srv, GeneratedUnixMs = Utc().ToUnixTimeMilliseconds() + 5, Entries =
            { new LeaderboardEntryIn { Key = Key(7_000_001), Name = "P7000001", ClassSolo = new LeaderboardStats { Wins = 6, Losses = 5, ClassId = 3, Grade = 9, Rate = 120 } } } });
        var row = raw.Board(LeaderboardBoards.ClassSolo, 10, 1).Rows.Single();
        Assert.Equal((5u, 2u, 100f), (row.Wins, row.ClassId, row.Rate));   // pending: the old numbers
        w.OnLocalResult(7_000_002, room, FedOutcome.Loss, "", "local");
        w.Pump();
        row = raw.Board(LeaderboardBoards.ClassSolo, 10, 1).Rows.Single();
        Assert.Equal((6u, 3u, 120f), (row.Wins, row.ClassId, row.Rate));
    }

    [Fact]
    public void Ledger_DecideIsIdempotent_ByMatchAndPlayer()
    {
        var l = Ledger();
        l.Activate(Array.Empty<(uint, string, string, LeaderboardStats)>());
        var gid = $"{_key.ServerId}/7000001";
        var at = Utc().ToUnixTimeSeconds();
        l.NoteClaim(60, gid, FedOutcome.Win, Row(7_000_001), at);
        l.NoteClaim(60, gid, FedOutcome.Win, Row(7_000_001), at + 2);   // retry
        var ok = new Dictionary<string, string> { [gid] = FedOutcome.Win };
        Assert.Equal(1, l.Decide("m1", 60, at, new[] { gid }, ok, ""));
        Assert.Equal(0, l.Decide("m1", 60, at, new[] { gid }, ok, ""));   // the same verdict again
        Assert.Equal(0, l.Decide("m1", 60, at, new[] { gid }, null, "mismatch"));   // a conflicting later verdict can't undo it
        Assert.Equal(1, l.PublishedCount);
        Assert.Equal(0, l.WithheldCount);
        Assert.Equal((1u, 0u), (l.Publish(Srv, Key(7_000_001), LeaderboardBoards.Mix, new LeaderboardStats { Wins = 9, Losses = 9 }) is { } st ? (st.Wins, st.Losses) : (0u, 0u)));
    }
}
