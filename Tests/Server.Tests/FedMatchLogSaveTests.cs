using System.Text;
using Exvs2.Master.Protocol;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using nue.protocol.exvs;
using ServerInfinite.Federation;
using ServerInfinite.Handlers.Game.Online;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Config;
using ServerInfinite.Persistence;
using Xunit;

namespace Server.Tests;

/// <summary>
/// [2026-11-23 federation trust T0] SaveVsmOnResult with the watch-only match log on: the database ends up byte-for-byte
/// the same as with it off (no stat, history, class, leaderboard input or card change), a cross-server result becomes
/// exactly one claim (a retried save is a duplicate), and a same-server room is not watched.
/// </summary>
public sealed class FedMatchLogSaveTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fedlog-save-" + Guid.NewGuid().ToString("n"));
    private const int Block = 7;
    private static uint FedRoom(uint seq) => 0x80000000u | ((uint)Block << 19) | seq;

    public FedMatchLogSaveTests() => OnlineBattleResults.ResetForTests();

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed class NoNetwork : IFedTransport
    {
        public Task<FedHttpResult> SendAsync(string baseUrl, string method, string path, IReadOnlyDictionary<string, string> headers, byte[] body, int timeoutMs, CancellationToken ct) =>
            throw new HttpRequestException("no network in this test");
    }

    private FederationNode Node()
    {
        var key = FedKey.Create();
        var cfg = new FederationConfigurations { Enabled = true, MatchLog = new FedMatchLogConfigurations { Enabled = true } };
        var node = new FederationNode(cfg, new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1), key, new NoNetwork(), Block, "test", "IB-test");
        node.Watch = new FedResultWatch(new FedMatchLog(_dir, key, cfg.MatchLog), key, cfg.MatchLog);
        return node;
    }

    private sealed class Db : IDisposable
    {
        public readonly SqliteConnection Conn = new("DataSource=:memory:");
        public Db()
        {
            Conn.Open();
            using var ctx = Ctx();
            ctx.Database.Migrate();
        }
        public ServerDbContext Ctx() => new(new DbContextOptionsBuilder<ServerDbContext>().UseSqlite(Conn).Options);
        public void Dispose() => Conn.Dispose();

        /// <summary>Every row of every table (timestamps written by the clock left out).</summary>
        public string Dump(ISet<string>? skip = null)
        {
            var sb = new StringBuilder();
            var tables = new List<string>();
            using (var cmd = Conn.CreateCommand())
            {
                cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsHistory' ORDER BY name";
                using var r = cmd.ExecuteReader();
                while (r.Read()) tables.Add(r.GetString(0));
            }
            foreach (var t in tables)
            {
                using var cmd = Conn.CreateCommand();
                cmd.CommandText = $"SELECT * FROM \"{t}\" ORDER BY rowid";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    sb.Append(t).Append(':');
                    for (var i = 0; i < r.FieldCount; i++)
                    {
                        var v = r.IsDBNull(i) ? "null" : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture) ?? "";
                        if (System.Text.RegularExpressions.Regex.IsMatch(v, @"^\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}")) v = "<time>";
                        if (skip?.Contains($"{t}.{r.GetName(i)}") == true) v = "<random at card creation>";
                        sb.Append(r.GetName(i)).Append('=').Append(v).Append(';');
                    }
                    sb.AppendLine();
                }
            }
            return sb.ToString();
        }
    }

    private static CardProfile NewCard(Db db)
    {
        using var ctx = db.Ctx();
        var card = new CardProfile
        {
            AccessCode = "test-a", ChipId = "test-a", SessionId = "sess-a", UserName = "PILOT-A", IsNewCard = false,
            DistinctTeamFormationToken = "0123456789abcdef",
        };
        ctx.CardProfiles.Add(card);
        ctx.SaveChangesAsync().GetAwaiter().GetResult();
        return card;
    }

    private static Request Save(CardProfile card, uint roomId, bool win, ulong playedAt = 1794730125) => new()
    {
        Type = MethodType.MthdSaveVsmOnResult, RequestId = "t",
        save_vsm_on_result = new Request.SaveVsmOnResult
        {
            PilotId = (uint)card.Id, SessionId = card.SessionId, ShuffleFlag = true,
            Result = new Request.SaveVsmOnResult.PlayResultGroup
            {
                PlayedAt = playedAt, WinFlag = win, VsElapsedTime = 100, StageId = 5, MstMobileSuitId = 313, SkillPointMobileSuitId = 313,
                ResultScore = 1000, LevelId = 3, PlayerLevelId = 3, Gp = 150, GivenDamage = 800, TakenDamage = 700, RoomId = roomId,
                OnlineMatchingMode = OnlineMatchingMode.OmmClass, BadgeId = 1,
                Partner = new AdversaryManGroup { PilotId = 0, CpuFlag = 1, MstMobileSuitId = 402 },
                class_match_result = new Request.SaveVsmOnResult.PlayResultGroup.ClassMatchResult
                {
                    ClassIdSolo = 2, ClassIdTeam = 2, BeforeRate = 1500f, AfterRate = win ? 1520f : 1485f, ObtainedRate = win ? 20f : -15f, GradeId = 3,
                },
            },
        },
    };

    private static void Send(Db db, Request r, FederationNode? node)
    {
        using var ctx = db.Ctx();
        var h = new SaveVsmOnResultCommandHandler(NullLogger<SaveVsmOnResultCommandHandler>.Instance, ctx,
            Options.Create(new CardServerConfig { LogNetworkReport = false }), fed: node);
        Assert.Equal(Error.Success, h.Handle(new SaveVsmOnResultCommand(r), CancellationToken.None).GetAwaiter().GetResult().Error);
    }

    [Fact]
    public void WatchOn_DatabaseIsIdenticalToWatchOff_AndOneClaimPerResult()
    {
        var node = Node();
        using var off = new Db();
        using var on = new Db();
        var cOff = NewCard(off);
        var cOn = NewCard(on);
        var room = FedRoom(11);
        // values a new card gets at random (default tag names ...) differ between the two databases before any save
        var skip = RandomColumns(off.Dump(), on.Dump());
        Assert.True(skip.Count <= 4, string.Join(",", skip));
        foreach (var (db, card, n) in new[] { (off, cOff, (FederationNode?)null), (on, cOn, node) })
        {
            OnlineBattleResults.ResetForTests();
            Send(db, Save(card, room, win: true), n);
            Send(db, Save(card, room, win: true), n);                          // the cab retries the same save
            Send(db, Save(card, FedRoom(12), win: false, playedAt: 1794730999), n);
            Send(db, Save(card, 4242, win: true, playedAt: 1794731999), n);  // same-server room: not watched
        }
        node.Watch!.Pump();
        Assert.Equal(off.Dump(skip), on.Dump(skip));
        Assert.Contains("TotalWin=2;", on.Dump(skip));   // the saves really happened (2 wins: rooms 11 and 4242)
        Assert.Equal(2, node.Watch.ClaimsLocal);       // rooms 11 and 12
        Assert.Equal(1, node.Watch.ClaimsDuplicate);   // the retry
        Assert.Equal(0, node.Watch.ClaimsNotFed);      // room 4242 is never even handed to the watch
        Assert.True(node.Watch.Log.Verify().Ok);
        var text = File.ReadAllText(Directory.GetFiles(_dir, "matchlog-*.jsonl").Single());
        Assert.Contains($"\"gid\":\"{node.SelfId}/{PilotId.Wire(cOn.Id)}\"", text);
        Assert.DoesNotContain("PILOT-A", text);
        Assert.DoesNotContain("test-a", text);   // access code / chip id
        Assert.DoesNotContain("sess-a", text);
    }

    private static HashSet<string> RandomColumns(string a, string b)
    {
        var set = new HashSet<string>();
        foreach (var (la, lb) in a.Split('\n').Zip(b.Split('\n')))
        {
            if (la == lb) continue;
            var table = la[..la.IndexOf(':')];
            foreach (var (ca, cb) in la[(la.IndexOf(':') + 1)..].Split(';').Zip(lb[(lb.IndexOf(':') + 1)..].Split(';')))
                if (ca != cb) set.Add($"{table}.{ca[..ca.IndexOf('=')]}");
        }
        return set;
    }

    [Fact]
    public void WatchOff_OrNoFederation_SavesExactlyAsBefore()
    {
        using var db = new Db();
        var card = NewCard(db);
        Send(db, Save(card, FedRoom(13), win: true), null);
        using var ctx = db.Ctx();
        Assert.Equal(1u, ctx.WinLossRecordDbSet.Single(x => x.CardId == card.Id).TotalWin);
        Assert.Equal(1, ctx.BattleHistoryDbSet.Count(x => x.CardId == card.Id));
    }

    [Fact]
    public void TagResultClaim_IsWatchOnly_AndValidated()
    {
        var node = Node();
        var on = new CardServerConfig();
        on.Federation.MatchLog.Enabled = true;
        var c = new ServerInfinite.Controllers.ResultClaimController(Options.Create(on), node);
        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(c.Post(new() { PilotId = 7_000_001, RoomId = FedRoom(20), Outcome = "won" }));
        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(c.Post(new() { PilotId = 0, RoomId = FedRoom(20), Win = true }));
        Assert.Contains("watched = True", Body(c.Post(new() { PilotId = 7_000_001, RoomId = FedRoom(20), Win = true })));
        Assert.Contains("not a cross-server room", Body(c.Post(new() { PilotId = 7_000_001, RoomId = 99, Outcome = "loss" })));
        node.Watch!.Pump();
        Assert.Equal(1, node.Watch.ClaimsLocal);
        // switched off for card servers: accepted, ignored
        var off = new CardServerConfig();
        off.Federation.MatchLog.AcceptCardServerClaims = false;
        var c2 = new ServerInfinite.Controllers.ResultClaimController(Options.Create(off), node);
        Assert.Contains("watched = False", Body(c2.Post(new() { PilotId = 7_000_002, RoomId = FedRoom(21), Win = false })));
        node.Watch.Pump();
        Assert.Equal(1, node.Watch.ClaimsLocal);
    }

    // [2026-11-23 confirmed leaderboard] ------------------------------------------------------------------------------

    private (FederationNode Node, ConfirmedLeaderboard Ledger) GatedNode()
    {
        var node = Node();
        var ledger = new ConfirmedLeaderboard(Path.Combine(_dir, "ledger.json"));
        ledger.Activate(Array.Empty<(uint, string, string, LeaderboardStats)>());
        node.Watch!.Ledger = ledger;
        node.WatchLocalRooms(true);
        return (node, ledger);
    }

    [Fact]
    public void ConfirmedLeaderboard_SaveClaimsTheRightRow_AndTheHumansItSaw_DatabaseUnchanged()
    {
        var (node, ledger) = GatedNode();
        var identity = new ServerInfinite.Leaderboards.LeaderboardIdentity(Enumerable.Repeat((byte)7, 32).ToArray());
        using var off = new Db();
        using var on = new Db();
        var cOff = NewCard(off);
        var cOn = NewCard(on);
        var skip = RandomColumns(off.Dump(), on.Dump());
        foreach (var (db, card, n) in new[] { (off, cOff, (FederationNode?)null), (on, cOn, node) })
        {
            OnlineBattleResults.ResetForTests();
            var r = Save(card, 4242, win: true);   // a room this matchmaker made: watched now
            r.save_vsm_on_result.Result.Foes.Add(new AdversaryManGroup { PilotId = 7_000_042, CpuFlag = 0 });
            r.save_vsm_on_result.Result.Foes.Add(new AdversaryManGroup { PilotId = 0, CpuFlag = 1 });
            using var ctx = db.Ctx();
            var h = new SaveVsmOnResultCommandHandler(NullLogger<SaveVsmOnResultCommandHandler>.Instance, ctx,
                Options.Create(new CardServerConfig { LogNetworkReport = false }), fed: n, identity: identity);
            Assert.Equal(Error.Success, h.Handle(new SaveVsmOnResultCommand(r), CancellationToken.None).GetAwaiter().GetResult().Error);
        }
        node.Watch!.Pump();
        Assert.Equal(off.Dump(skip), on.Dump(skip));   // the gate never touches the card's own stats
        Assert.Equal(1, node.Watch.ClaimsLocal);
        Assert.Equal(1, ledger.PendingCount);          // waiting for the other cabs; nothing published yet
        Assert.Equal(0, ledger.PublishedCount);
        var text = File.ReadAllText(Directory.GetFiles(_dir, "matchlog-*.jsonl").Single());
        Assert.Contains("\"seen\":[7000042]", text);
        Assert.DoesNotContain(identity.KeyFor(cOn.Id), text);   // the board key stays off the shared log
    }

    [Fact]
    public void ConfirmedLeaderboard_TagResultClaim_LocalRoom_WithRowAndAbandon()
    {
        var (node, ledger) = GatedNode();
        var on = new CardServerConfig();
        on.Federation.MatchLog.Enabled = true;
        var c = new ServerInfinite.Controllers.ResultClaimController(Options.Create(on), node);
        var key = new string('a', 32);
        Assert.Contains("gated = True", Body(c.Post(new() { PilotId = 2_000_001, RoomId = 99, Outcome = "loss", LbKey = key, Board = "mix", Seen = new() { 2_000_002 } })));
        Assert.Contains("watched = True", Body(c.Post(new() { PilotId = 2_000_002, RoomId = 99, Outcome = "abandon" })));
        Assert.Contains("watched = True", Body(c.Post(new() { PilotId = 2_000_001, RoomId = 99, Outcome = "loss", LbKey = key, Board = "mix" })));   // retry
        node.Watch!.Pump();
        Assert.Equal(2, node.Watch.ClaimsLocal);
        Assert.Equal(1, node.Watch.ClaimsDuplicate);
        Assert.Equal(2, ledger.PendingCount);   // both players wait for the rest of the room (the abandon moves no row)
    }

    [Fact]
    public void ResultClaimEndpoint_RefusesAPilotWhoIsNotInTheMatchRecord()
    {
        // [2026-11-23 fed-release] a stray claim is refused at claim time (400 not-in-match) instead of disputing the match
        var node = Node();
        var on = new CardServerConfig();
        on.Federation.MatchLog.Enabled = true;
        var c = new ServerInfinite.Controllers.ResultClaimController(Options.Create(on), node);
        var room = FedRoom(30);
        var self = node.Watch!.SelfId;
        node.Watch.OnRecord(new System.Text.Json.Nodes.JsonObject
        {
            ["type"] = "exvs2.match-record", ["v"] = 1, ["matchId"] = $"{self}/{room}/o1", ["host"] = self, ["roomId"] = room, ["world"] = 23,
            ["committedAt"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["sides"] = new System.Text.Json.Nodes.JsonArray(
                new System.Text.Json.Nodes.JsonObject { ["team"] = 0, ["gids"] = new System.Text.Json.Nodes.JsonArray($"{self}/7000001") },
                new System.Text.Json.Nodes.JsonObject { ["team"] = 1, ["gids"] = new System.Text.Json.Nodes.JsonArray("srv1-peerpeerpeerpeerpe/9000001") }),
        });
        node.Watch.Pump();
        var refused = c.Post(new() { PilotId = 7_000_009, RoomId = room, Outcome = "win" });
        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(refused);
        Assert.Contains("not-in-match", Body(refused));
        Assert.Contains("watched = True", Body(c.Post(new() { PilotId = 7_000_001, RoomId = room, Outcome = "win" })));
        node.Watch.Pump();
        Assert.Equal(1, node.Watch.ClaimsLocal);
        Assert.Equal(1, node.Watch.ClaimsNotInRecord);
    }

    [Fact]
    public void ResultClaimEndpoint_AcceptsARemappedTagTeamPilot_AndStillRefusesAStray()
    {
        // [2026-11-23 result-fixes] the LA cab is listed as Taipei/{pilot} in the record; the cab still posts to LA
        var node = Node();
        var on = new CardServerConfig();
        on.Federation.MatchLog.Enabled = true;
        var c = new ServerInfinite.Controllers.ResultClaimController(Options.Create(on), node);
        var room = FedRoom(40);
        var self = node.Watch!.SelfId;
        const string teamHome = "srv1-taipeitaipetaipeitai";
        node.Watch.OnRecord(new System.Text.Json.Nodes.JsonObject
        {
            ["type"] = "exvs2.match-record", ["v"] = 1, ["matchId"] = $"{self}/{room}/o2", ["host"] = self, ["roomId"] = room, ["world"] = 14,
            ["committedAt"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["sides"] = new System.Text.Json.Nodes.JsonArray(
                new System.Text.Json.Nodes.JsonObject { ["team"] = 0, ["gids"] = new System.Text.Json.Nodes.JsonArray($"{teamHome}/7000001", $"{teamHome}/7000002") },
                new System.Text.Json.Nodes.JsonObject { ["team"] = 1, ["gids"] = new System.Text.Json.Nodes.JsonArray("srv1-peerpeerpeerpeerpe/9000001", "srv1-peerpeerpeerpeerpe/9000002") }),
        });
        node.Watch.Pump();
        Assert.Contains("watched = True", Body(c.Post(new() { PilotId = 7_000_001, RoomId = room, Outcome = "win" })));
        var refused = c.Post(new() { PilotId = 7_000_009, RoomId = room, Outcome = "win" });
        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(refused);
        Assert.Contains("not-in-match", Body(refused));
        node.Watch.Pump();
        Assert.Equal(1, node.Watch.ClaimsLocal);
        Assert.Equal(1, node.Watch.ClaimsNotInRecord);
    }

    private static string Body(Microsoft.AspNetCore.Mvc.IActionResult r) =>
        ((Microsoft.AspNetCore.Mvc.ObjectResult)r).Value?.ToString() ?? "";
}
