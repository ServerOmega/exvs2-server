using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-11-23 confirmed leaderboard] Cross-matchmaker 2v2s on the federation harness: the host decides once every
/// cab of both servers claimed, sends its signed verdict to the other home, and each home publishes only its own players.</summary>
public sealed class ConfirmedLeaderboardFederationTests : IDisposable
{
    private const uint Mix = 23;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "conflb-fed-" + Guid.NewGuid().ToString("n"));
    private double _offset;
    private DateTimeOffset Utc() => DateTimeOffset.UtcNow.AddSeconds(_offset);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static PlayerConn Wired() => new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 };

    private sealed class Home
    {
        public FedServer S = null!;
        public FedResultWatch W = null!;
        public ConfirmedLeaderboard L = null!;
        public LeaderboardStore Board = null!;
        public long Gen = 1;
    }

    private static string Key(uint pilot) => (pilot.ToString("x") + new string('b', 32))[..32];

    private Home Attach(FedServer s, string? suffix = null)
    {
        var cfg = new FedMatchLogConfigurations { Enabled = true, ClaimWindowHours = 1 };
        s.Cfg.MatchLog = cfg;
        var dir = Path.Combine(_root, s.Name);
        Directory.CreateDirectory(dir);
        var l = new ConfirmedLeaderboard(Path.Combine(dir, "ledger.json"), new ConfirmedLeaderboard.Options { PendingSeconds = 2 * 3600 }, Utc);
        var board = new LeaderboardStore(Path.Combine(dir, "lb.json")) { MinMatches = 1, MinSubmitInterval = TimeSpan.Zero };
        l.Activate(board.RawRows());
        board.Gate = l;
        var w = new FedResultWatch(new FedMatchLog(Path.Combine(dir, "log" + suffix), s.Key, cfg, Utc), s.Key, cfg, Utc) { Ledger = l, WatchLocalRooms = true };
        s.Node.Watch = w;
        return new Home { S = s, W = w, L = l, Board = board };
    }

    private static void Snap(Home h, params (uint Pilot, uint W, uint L)[] cards) => h.Board.Submit(new LeaderboardSubmission
    {
        ServerId = (uint)h.S.Block, GeneratedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + h.Gen++, Full = true,
        Entries = cards.Select(c => new LeaderboardEntryIn { Key = Key(c.Pilot), Name = "P" + c.Pilot, Mix = new LeaderboardStats { Wins = c.W, Losses = c.L } }).ToList(),
    });

    private static (uint W, uint L)? Shown(Home h, uint pilot) =>
        h.Board.Board(LeaderboardBoards.Mix, 100, 1).Rows.Where(r => r.Name == "P" + pilot).Select(r => ((uint, uint)?)(r.Wins, r.Losses)).FirstOrDefault();

    private static LeaderboardRowRef Row(Home h, uint pilot) => new((uint)h.S.Block, Key(pilot), LeaderboardBoards.Mix);

    /// <summary>Two cabs on each server in one cross-server 2v2. Returns the room and each cab's (home, am, team).</summary>
    private static async Task<(uint Room, List<(Home H, uint Am, uint Team)> Cabs)> TwoVTwo(FedWorld w, Home la, Home fr)
    {
        var entries = new[] { (la, w.Enter(la.S, Mix, Wired())), (la, w.Enter(la.S, Mix, Wired())), (fr, w.Enter(fr.S, Mix, Wired())), (fr, w.Enter(fr.S, Mix, Wired())) };
        await w.Pump(4);
        var room = w.Room(la.S, entries[0].Item2.Node)!;
        Assert.True(Matchmaker.IsFedRoomId(room.RoomId));
        var cabs = entries.Select(e => (e.Item1, e.Item2.Am, room.Clients.Single(c => c.Client.NodeId == e.Item2.Node).GroupId)).ToList();
        await w.Pump(1);   // records written (host built, home verified)
        return (room.RoomId, cabs);
    }

    private void Baseline(Home la, Home fr, List<(Home H, uint Am, uint Team)> cabs)
    {
        // every card already has 10-10 before the match: snapshots arrive after the gate is on (new cards: baseline 0)
        Snap(la, cabs.Where(c => c.H == la).Select(c => (c.Am, 10u, 10u)).ToArray());
        Snap(fr, cabs.Where(c => c.H == fr).Select(c => (c.Am, 10u, 10u)).ToArray());
        // ...and the gate is switched on now (fresh ledger), so those 10-10 rows are the grandfathered baseline
        foreach (var h in new[] { la, fr })
        {
            h.L = new ConfirmedLeaderboard(Path.Combine(_root, h.S.Name, "ledger2.json"), new ConfirmedLeaderboard.Options { PendingSeconds = 2 * 3600 }, Utc);
            Assert.True(h.L.Activate(h.Board.RawRows()));
            h.Board.Gate = h.L;
            h.W.Ledger = h.L;
        }
    }

    private static void SnapAfter(Home la, Home fr, List<(Home H, uint Am, uint Team)> cabs, uint winner)
    {
        Snap(la, cabs.Where(c => c.H == la).Select(c => (c.Am, c.Team == winner ? 11u : 10u, c.Team == winner ? 10u : 11u)).ToArray());
        Snap(fr, cabs.Where(c => c.H == fr).Select(c => (c.Am, c.Team == winner ? 11u : 10u, c.Team == winner ? 10u : 11u)).ToArray());
    }

    private (FedWorld W, Home La, Home Fr) Two()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101);
        var fr = w.Add("fr", 202);
        w.Start();
        return (w, Attach(la), Attach(fr));
    }

    [Fact]
    public async Task AllFourCabsOnTwoMatchmakers_EachHomePublishesItsOwnPlayers_Once()
    {
        var (w, la, fr) = Two();
        var (room, cabs) = await TwoVTwo(w, la, fr);
        foreach (var c in cabs) c.H.S.Node.ResultSaved(c.Am, room, c.Team == 0, "h", Row(c.H, c.Am));
        await w.Pump(3);
        var host = la.W.VerifiedCount == 1 ? la : fr;
        var home = host == la ? fr : la;
        Assert.Equal(1, host.W.VerifiedCount);
        Assert.Equal(1, host.W.VerdictsSent);
        Assert.Equal(1, home.W.VerdictsFromPeers);
        Assert.Equal(2, la.L.PublishedCount);   // each home: only its own two players
        Assert.Equal(2, fr.L.PublishedCount);
        SnapAfter(la, fr, cabs, winner: 0);
        foreach (var c in cabs)
            Assert.Equal(c.Team == 0 ? (1u, 0u) : (0u, 1u), Shown(c.H, c.Am));   // new cards: only the confirmed match
        // the host sends the verdict again (retry after a lost reply / restart): nothing is counted twice
        await w.Pump(2);
        Assert.Equal(2, home.L.PublishedCount);
        Assert.True(la.W.Log.Verify().Ok && fr.W.Log.Verify().Ok);
    }

    [Fact]
    public async Task OneCabOnTheOtherMatchmakerNeverClaims_WithheldOnBothHomes()
    {
        var (w, la, fr) = Two();
        var (room, cabs) = await TwoVTwo(w, la, fr);
        Baseline(la, fr, cabs);
        var silent = cabs.Last();
        foreach (var c in cabs.Where(c => c != silent)) c.H.S.Node.ResultSaved(c.Am, room, c.Team == 0, "h", Row(c.H, c.Am));
        await w.Pump(3);
        Assert.Equal(0, la.L.PublishedCount + fr.L.PublishedCount);
        Assert.Equal(3, la.L.PendingCount + fr.L.PendingCount);
        _offset += 3601;   // the 1 h claim window passes
        await w.Pump(3);
        Assert.Equal(1, la.W.IncompleteCount + fr.W.IncompleteCount);
        Assert.Equal(3, la.L.WithheldCount + fr.L.WithheldCount);
        Assert.Equal(0, la.L.PendingCount + fr.L.PendingCount);
        SnapAfter(la, fr, cabs, winner: 0);
        foreach (var c in cabs) Assert.Equal((10u, 10u), Shown(c.H, c.Am));
    }

    [Fact]
    public async Task OneCabDisagrees_AcrossMatchmakers_WithheldEverywhere()
    {
        var (w, la, fr) = Two();
        var (room, cabs) = await TwoVTwo(w, la, fr);
        Baseline(la, fr, cabs);
        var liar = cabs.First(c => c.H == fr && c.Team == 1) is var x && x.H != null ? x : cabs.First(c => c.Team == 1);
        foreach (var c in cabs) c.H.S.Node.ResultSaved(c.Am, room, c == liar || c.Team == 0, "h", Row(c.H, c.Am));
        await w.Pump(3);
        Assert.Equal(1, la.W.DisputedCount + fr.W.DisputedCount);
        Assert.Equal(0, la.L.PublishedCount + fr.L.PublishedCount);
        Assert.Equal(4, la.L.WithheldCount + fr.L.WithheldCount);
        SnapAfter(la, fr, cabs, winner: 0);
        foreach (var c in cabs) Assert.Equal((10u, 10u), Shown(c.H, c.Am));
    }

    [Fact]
    public async Task HostRestart_ResendsItsVerdict_HomeDedupes()
    {
        var (w, la, fr) = Two();
        var (room, cabs) = await TwoVTwo(w, la, fr);
        foreach (var c in cabs) c.H.S.Node.ResultSaved(c.Am, room, c.Team == 0, "h", Row(c.H, c.Am));
        await w.Pump(3);
        var host = la.W.VerifiedCount == 1 ? la : fr;
        var home = host == la ? fr : la;
        Assert.Equal(2, home.L.PublishedCount);
        // the host restarts (log + ledger reopened): it re-applies and re-sends the verdict; nobody counts it twice
        var dir = Path.Combine(_root, host.S.Name);
        var l2 = new ConfirmedLeaderboard(Path.Combine(dir, "ledger.json"), new ConfirmedLeaderboard.Options { PendingSeconds = 2 * 3600 }, Utc);
        var w2 = new FedResultWatch(new FedMatchLog(Path.Combine(dir, "log"), host.S.Key, host.S.Cfg.MatchLog, Utc), host.S.Key, host.S.Cfg.MatchLog, Utc) { Ledger = l2, WatchLocalRooms = true };
        host.S.Node.Watch = w2;
        await w.Pump(3);
        Assert.Equal(1, w2.VerdictsSent);
        Assert.Equal(2, l2.PublishedCount);
        Assert.Equal(2, home.L.PublishedCount);
        Assert.Equal(1, home.W.ClaimsDuplicate);   // the re-sent verdict
    }

    [Fact]
    public async Task ForgedOrLyingVerdicts_AreRefused_OrWithheld()
    {
        var (w, la, fr) = Two();
        var (room, cabs) = await TwoVTwo(w, la, fr);
        // only the home's own cabs claim (loss); the host's cabs don't, so the real verdict never comes in this test
        var host = w.Servers.Single(s => s.Mm.FedCounters().Committed == 1);
        var homeH = host == la.S ? fr : la;
        var hostH = host == la.S ? la : fr;
        var mine = cabs.Where(c => c.H == homeH).ToList();
        foreach (var c in mine) c.H.S.Node.ResultSaved(c.Am, room, false, "h", Row(c.H, c.Am));
        await w.Pump(2);
        var gids = cabs.Select(c => $"{c.H.S.Key.ServerId}/{c.Am}").ToList();
        JsonObject Verdict(FedKey signer, string matchIdHost, string outcomeForHome)
        {
            var v = new JsonObject
            {
                ["type"] = "exvs2.verdict", ["v"] = 1, ["matchId"] = $"{matchIdHost}/{room}/forged", ["host"] = host.Key.ServerId, ["roomId"] = room,
                ["verdict"] = "verified", ["reasons"] = new JsonArray(), ["claims"] = new JsonArray(), ["players"] = 4, ["claimed"] = 4, ["teams"] = 2,
                ["peers"] = new JsonArray(), ["observeOnly"] = false, ["scope"] = "cross", ["committedAt"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ["gids"] = new JsonArray(gids.Select(g => (JsonNode)JsonValue.Create(g)!).ToArray()),
                ["outcomes"] = new JsonObject(gids.Select(g => new KeyValuePair<string, JsonNode?>(g, g.StartsWith(homeH.S.Key.ServerId) ? outcomeForHome : "loss"))),
            };
            v["sig"] = signer.Sign(FedCanonical.Bytes(v));
            return v;
        }
        // signed by another key
        var (ok1, b1, _) = await host.Node.CallPeerAsync(homeH.S.Key.ServerId, "/verdict", new JsonObject { ["verdict"] = Verdict(FedKey.Create(), host.Key.ServerId, "loss") });
        Assert.False(ok1);
        Assert.Contains("signature", (string?)b1?["error"]);
        // a match id that isn't the sender's
        var (ok2, b2, _) = await host.Node.CallPeerAsync(homeH.S.Key.ServerId, "/verdict", new JsonObject { ["verdict"] = Verdict(host.Key, homeH.S.Key.ServerId, "loss") });
        Assert.False(ok2);
        Assert.Contains("not its match", (string?)b2?["error"]);
        Assert.Equal(2, homeH.W.VerdictsRefused);
        // [fed-release] the real host, but a match id the home has no record of: refused, nothing decided
        var (ok2b, b2b, _) = await host.Node.CallPeerAsync(homeH.S.Key.ServerId, "/verdict", new JsonObject { ["verdict"] = Verdict(host.Key, host.Key.ServerId, "loss") });
        Assert.False(ok2b);
        Assert.Contains("no matching record", (string?)b2b?["error"]);
        Assert.Equal(3, homeH.W.VerdictsRefused);
        Assert.Equal(0, homeH.L.WithheldCount);
        // a validly signed verdict for the real match that says the home's players WON although their own cabs said loss:
        // withheld, not published
        var real = RecordId(homeH, room);
        var lying = Verdict(host.Key, host.Key.ServerId, "win");
        lying["matchId"] = real;
        lying.Remove("sig");
        lying["sig"] = host.Key.Sign(FedCanonical.Bytes(lying));
        var (ok3, _, _) = await host.Node.CallPeerAsync(homeH.S.Key.ServerId, "/verdict", new JsonObject { ["verdict"] = lying });
        Assert.True(ok3);
        Assert.Equal(0, homeH.L.PublishedCount);
        Assert.Equal(2, homeH.L.WithheldCount);
        Assert.Equal(2, (long)homeH.L.StatusJson()["withheldReasons"]!["home-disagrees"]!);
        Assert.Equal(0, hostH.L.PublishedCount);
    }

    /// <summary>The match id of the record a home logged for a room.</summary>
    private static string RecordId(Home h, uint room) =>
        h.W.Log.ReadAll().Where(e => (string?)e["kind"] == FedResultWatch.KindRecord && (uint?)e["body"]?["roomId"] == room)
            .Select(e => (string?)e["body"]?["matchId"] ?? "").Last();

    private static JsonObject SignedVerdict(FedKey signer, string matchId, uint room, IEnumerable<string> gids, string scope, string outcome = "win")
    {
        var g = gids.OrderBy(x => x, StringComparer.Ordinal).ToList();
        var v = new JsonObject
        {
            ["type"] = "exvs2.verdict", ["v"] = 1, ["matchId"] = matchId, ["host"] = signer.ServerId, ["roomId"] = room,
            ["verdict"] = "verified", ["reasons"] = new JsonArray(), ["claims"] = new JsonArray(), ["players"] = g.Count, ["claimed"] = g.Count, ["teams"] = 2,
            ["peers"] = new JsonArray(), ["observeOnly"] = false, ["scope"] = scope, ["committedAt"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["gids"] = new JsonArray(g.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
            ["outcomes"] = new JsonObject(g.Select(x => new KeyValuePair<string, JsonNode?>(x, outcome))),
        };
        v["sig"] = signer.Sign(FedCanonical.Bytes(v));
        return v;
    }

    [Fact]
    public async Task LinkedPeerThatIsNotTheHost_CannotDecideACrossRoom()
    {
        // [fed-lab FV2] la and fr play a cross room with one cab silent; z (linked to both, not in the room) "verifies" it
        var w = new FedWorld();
        var a = w.Add("la", 101);
        var b = w.Add("fr", 202);
        var zs = w.Add("zz", 303);
        w.Start();
        var la = Attach(a);
        var fr = Attach(b);
        Attach(zs);
        var (room, cabs) = await TwoVTwo(w, la, fr);
        Baseline(la, fr, cabs);
        var silent = cabs.Last();
        foreach (var c in cabs.Where(c => c != silent)) c.H.S.Node.ResultSaved(c.Am, room, c.Team == 0, "h", Row(c.H, c.Am));
        await w.Pump(2);
        var gids = cabs.Select(c => $"{c.H.S.Key.ServerId}/{c.Am}").ToList();
        foreach (var target in new[] { la, fr })
        {
            var forged = SignedVerdict(zs.Key, $"{zs.Key.ServerId}/forged-{room}", room, gids, "cross");
            var (ok, body, _) = await zs.Node.CallPeerAsync(target.S.Key.ServerId, "/verdict", new JsonObject { ["verdict"] = forged });
            Assert.False(ok);
            Assert.Contains("not its room", (string?)body?["error"]);
            // the same forged verdict wearing the real match id (and still signed by z): not from that match's host
            var worn = SignedVerdict(zs.Key, RecordId(target, room), room, gids, "cross");
            var (ok2, body2, _) = await zs.Node.CallPeerAsync(target.S.Key.ServerId, "/verdict", new JsonObject { ["verdict"] = worn });
            Assert.False(ok2);
            Assert.Contains("not its match", (string?)body2?["error"]);
        }
        Assert.Equal(0, la.L.PublishedCount + fr.L.PublishedCount);
        SnapAfter(la, fr, cabs, winner: 0);
        foreach (var c in cabs) Assert.Equal((10u, 10u), Shown(c.H, c.Am));
    }

    [Fact]
    public async Task LinkedPeer_CannotDecideARoomTheHomeMadeItself()
    {
        // [fed-lab FV1] a local 2v2 on la with one cab silent; peer fr sends la a signed "verified" verdict for it
        var (w, la, fr) = Two();
        var e = Enumerable.Range(0, 4).Select(_ => w.Enter(la.S, Mix, Wired(), waited: 0)).ToList();
        await w.Pump(2);
        var room = w.Room(la.S, e[0].Node)!;
        Assert.False(Matchmaker.IsFedRoomId(room.RoomId));
        await w.Pump(1);
        Snap(la, e.Select(x => (x.Am, 10u, 10u)).ToArray());
        la.L = new ConfirmedLeaderboard(Path.Combine(_root, "la", "ledger-local.json"), new ConfirmedLeaderboard.Options { PendingSeconds = 2 * 3600 }, Utc);
        Assert.True(la.L.Activate(la.Board.RawRows()));
        la.Board.Gate = la.L; la.W.Ledger = la.L;
        foreach (var x in e.Take(3)) la.S.Node.ResultSaved(x.Am, room.RoomId, room.Clients.Single(c => c.Client.NodeId == x.Node).GroupId == 0, "h", Row(la, x.Am));
        await w.Pump(2);
        var gids = e.Select(x => $"{la.S.Key.ServerId}/{x.Am}").ToList();
        foreach (var scope in new[] { "local", "cross" })
        {
            var forged = SignedVerdict(fr.S.Key, $"{fr.S.Key.ServerId}/forged/{scope}", room.RoomId, gids, scope);
            var (ok, body, _) = await fr.S.Node.CallPeerAsync(la.S.Key.ServerId, "/verdict", new JsonObject { ["verdict"] = forged });
            Assert.False(ok);
            Assert.Contains(scope == "local" ? "local room" : "not its room", (string?)body?["error"]);
        }
        Assert.Equal(0, la.L.PublishedCount);
        Assert.Equal(3, la.L.PendingCount);
    }

    [Fact]
    public async Task OldHomeWithoutTheGate_DoesNotBlockTheHost()
    {
        var w = new FedWorld();
        var a = w.Add("la", 101);
        var b = w.Add("fr", 202);
        w.Start();
        var la = Attach(a);
        // fr runs T0 only (match log, no ledger): it claims, the host decides; the verdict send is accepted and ignored
        var cfg = new FedMatchLogConfigurations { Enabled = true, ClaimWindowHours = 1 };
        b.Cfg.MatchLog = cfg;
        var frW = new FedResultWatch(new FedMatchLog(Path.Combine(_root, "fr-t0"), b.Key, cfg, Utc), b.Key, cfg, Utc);
        b.Node.Watch = frW;
        var fr = new Home { S = b, W = frW, L = new ConfirmedLeaderboard(null), Board = new LeaderboardStore() };
        var (room, cabs) = await TwoVTwo(w, la, fr);
        foreach (var c in cabs) c.H.S.Node.ResultSaved(c.Am, room, c.Team == 0, "h", c.H == la ? Row(la, c.Am) : null);
        await w.Pump(3);
        Assert.Equal(1, la.W.VerifiedCount + frW.VerifiedCount);
        Assert.Equal(2, la.L.PublishedCount);
        Assert.Equal(0, (int)la.W.StatusJson()["forwardVerdictsWaiting"]!);
    }
}
