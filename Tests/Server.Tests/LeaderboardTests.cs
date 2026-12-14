using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using nue.protocol.exvs;
using ServerInfinite.Handlers.Game;
using ServerInfinite.Handlers.Game.Online;
using ServerInfinite.Leaderboards;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Config;
using ServerInfinite.Persistence;
using Xunit;

namespace Server.Tests;

/// <summary>
/// exvs2-lobbies 2026-11-16: global leaderboards, card-server side (snapshot from the DB, opaque keys, hidden names,
/// result -> snapshot -> store -> board) and the Class rate fix (IB LoadClassMatch tables, optional server fallback).
/// </summary>
public sealed class LeaderboardTests : IDisposable
{
    private static readonly byte[] Salt = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private readonly SqliteConnection _connection;
    private readonly ServerDbContext _db;
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "lb-tests-" + Guid.NewGuid().ToString("n"));

    public LeaderboardTests()
    {
        OnlineBattleResults.ResetForTests();
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _db = NewContext();
        _db.Database.Migrate();
        Directory.CreateDirectory(_tmp);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
        try { Directory.Delete(_tmp, true); } catch { }
    }

    private ServerDbContext NewContext() =>
        new(new DbContextOptionsBuilder<ServerDbContext>().UseSqlite(_connection).Options);

    private CardProfile NewCard(string session, string name)
    {
        var card = new CardProfile
        {
            AccessCode = "SECRETACCESS" + session,
            ChipId = "SECRETCHIP" + session,
            SessionId = session,
            UserName = name,
            IsNewCard = false,
            DistinctTeamFormationToken = Guid.NewGuid().ToString("n")[..16],
        };
        _db.CardProfiles.Add(card);
        _db.SaveChangesAsync().GetAwaiter().GetResult();
        return card;
    }

    private static CardServerConfig Config(bool fallback = false)
    {
        var c = new CardServerConfig { LogNetworkReport = false };
        c.OnlineMatching.ClassRateServerFallback = fallback;
        return c;
    }

    private static Request Save(CardProfile card, OnlineMatchingMode mode, bool shuffle, bool win, ulong playedAt,
        uint suit = 313, float? before = null, float? after = null, float obtained = 0f)
    {
        var result = new Request.SaveVsmOnResult.PlayResultGroup
        {
            PlayedAt = playedAt, WinFlag = win, VsElapsedTime = 100, StageId = 5, MstMobileSuitId = suit,
            SkillPointMobileSuitId = suit, ResultScore = 2500, ResultOrder = 1, LevelId = 3, PlayerLevelId = 3,
            GivenDamage = 800, TakenDamage = 700, BurstType = 1, RoomId = 9, OnlineMatchingMode = mode, BadgeId = 1,
        };
        result.Foes.Add(new AdversaryManGroup { PilotId = 3_000_456, CpuFlag = 0, MstMobileSuitId = 332 });
        if (mode == OnlineMatchingMode.OmmClass)
        {
            result.class_match_result = new Request.SaveVsmOnResult.PlayResultGroup.ClassMatchResult
            {
                ClassIdSolo = 1, ClassIdTeam = 2, BeforeRate = before ?? 1500f, AfterRate = after ?? 1500f,
                ObtainedRate = obtained, GradeId = 0,
            };
        }
        return new Request
        {
            Type = MethodType.MthdSaveVsmOnResult, RequestId = "t",
            save_vsm_on_result = new Request.SaveVsmOnResult
            {
                PilotId = (uint)card.Id, SessionId = card.SessionId, ShuffleFlag = shuffle, Result = result,
            },
        };
    }

    private void Send(Request r, CardServerConfig? config = null)
    {
        using var db = NewContext();
        var h = new SaveVsmOnResultCommandHandler(NullLogger<SaveVsmOnResultCommandHandler>.Instance, db,
            Options.Create(config ?? Config()));
        Assert.Equal(Error.Success, h.Handle(new SaveVsmOnResultCommand(r), CancellationToken.None).GetAwaiter().GetResult().Error);
    }

    private List<LeaderboardEntryIn> Snapshot(LeaderboardIdentity id, int min = 1)
    {
        using var db = NewContext();
        return LeaderboardSnapshotBuilder.BuildAsync(db, id, min).GetAwaiter().GetResult();
    }

    [Fact]
    public void SnapshotCarriesClassAndMixRecordsTopSuitAndAnOpaqueKey()
    {
        var a = NewCard("a", "ALPHA");
        var b = NewCard("b", "BRAVO");
        NewCard("c", "CHARLIE"); // never played online: not in the snapshot
        ulong t = 1794730000;
        Send(Save(a, OnlineMatchingMode.OmmFree, true, true, t++, suit: 313));
        Send(Save(a, OnlineMatchingMode.OmmFree, true, false, t++, suit: 313));
        Send(Save(a, OnlineMatchingMode.OmmFree, true, true, t++, suit: 401));
        Send(Save(a, OnlineMatchingMode.OmmClass, true, true, t++, suit: 77, after: 1512f, obtained: 12f));
        Send(Save(b, OnlineMatchingMode.OmmClass, false, false, t++, suit: 88, after: 1490f, obtained: -10f));

        var id = new LeaderboardIdentity(Salt);
        var snap = Snapshot(id);
        Assert.Equal(2, snap.Count);
        var ea = snap.Single(e => e.Name == "ALPHA");
        Assert.Equal(id.KeyFor(a.Id), ea.Key);
        Assert.Matches("^[0-9a-f]{32}$", ea.Key);
        Assert.NotNull(ea.Mix);
        Assert.Equal(2u, ea.Mix!.Wins);
        Assert.Equal(1u, ea.Mix.Losses);
        Assert.Equal(313u, ea.Mix.TopSuitId);
        Assert.NotNull(ea.ClassSolo);
        Assert.Equal(1u, ea.ClassSolo!.Wins);
        Assert.Equal(1512f, ea.ClassSolo.Rate);
        Assert.Equal(1u, ea.ClassSolo.ClassId);
        Assert.Equal(77u, ea.ClassSolo.TopSuitId);
        Assert.Null(ea.ClassTeam);

        var eb = snap.Single(e => e.Name == "BRAVO");
        Assert.NotNull(eb.ClassTeam);
        Assert.Equal(1u, eb.ClassTeam!.Losses);
        Assert.Equal(1490f, eb.ClassTeam.Rate);
        Assert.Equal(2u, eb.ClassTeam.ClassId);
        Assert.Null(eb.Mix);

        // nothing that identifies the card itself leaves the server
        var json = JsonSerializer.Serialize(new LeaderboardSubmission { ServerId = 3, GeneratedUnixMs = 1, Entries = snap });
        Assert.DoesNotContain("SECRETACCESS", json);
        Assert.DoesNotContain("SECRETCHIP", json);
        Assert.DoesNotContain("\"a\"", json); // session id
        // [fed-release] an unprefixed card server (no pilot id block) sends no pilot id at all
        Assert.DoesNotContain("pilot", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MinimumMatchesAndNamesAlwaysSent()
    {
        var a = NewCard("a", "ALPHA");
        var b = NewCard("b", "BRAVO");
        ulong t = 1794730000;
        for (var i = 0; i < 3; i++) Send(Save(a, OnlineMatchingMode.OmmFree, true, i % 2 == 0, t++));
        Send(Save(b, OnlineMatchingMode.OmmFree, true, true, t++));

        var id = new LeaderboardIdentity(Salt);
        Assert.Equal(2, Snapshot(id).Count);
        Assert.Single(Snapshot(id, min: 2));

        id.SetHidden(a.Id, true);
        // [2026-12-13 show names] the card's leaderboard name switch no longer hides or blanks the name
        var hidden = Snapshot(id).Single(e => e.Key == id.KeyFor(a.Id));
        Assert.False(hidden.Hidden);
        Assert.Equal("ALPHA", hidden.Name);
        id.SetHidden(a.Id, false);
        Assert.Equal("ALPHA", Snapshot(id).Single(e => e.Key == id.KeyFor(a.Id)).Name);

        var optIn = new LeaderboardIdentity(Salt, hideByDefault: true);
        Assert.All(Snapshot(optIn), e => Assert.False(e.Hidden));
        Assert.All(Snapshot(optIn), e => Assert.False(string.IsNullOrEmpty(e.Name)));
        optIn.SetHidden(b.Id, false);
        Assert.False(Snapshot(optIn).Single(e => e.Key == optIn.KeyFor(b.Id)).Hidden);
    }

    [Fact]
    public void IdentityKeysAreStablePerSaltAndPersisted()
    {
        var saltFile = Path.Combine(_tmp, "salt.txt");
        var hiddenFile = Path.Combine(_tmp, "hidden.json");
        var one = new LeaderboardIdentity(saltFile, hiddenFile);
        var key = one.KeyFor(1);
        Assert.Equal(key, one.KeyFor(1));
        Assert.NotEqual(key, one.KeyFor(2));
        Assert.True(File.Exists(saltFile));
        one.SetHidden(5, true);

        var again = new LeaderboardIdentity(saltFile, hiddenFile);
        Assert.Equal(key, again.KeyFor(1));
        Assert.True(again.IsHidden(5));
        Assert.False(again.IsHidden(1));

        var other = new LeaderboardIdentity(Path.Combine(_tmp, "salt2.txt"), null);
        Assert.NotEqual(key, other.KeyFor(1)); // another server's salt: unlinkable keys
    }

    [Fact]
    public void ResultToSnapshotToStoreToBoard()
    {
        var cards = Enumerable.Range(0, 3).Select(i => NewCard("s" + i, "P" + i)).ToList();
        ulong t = 1794730000;
        // P0: 6-0, P1: 3-3, P2: 2-0 (below MinMatches 5)
        for (var i = 0; i < 6; i++) Send(Save(cards[0], OnlineMatchingMode.OmmFree, true, true, t++));
        for (var i = 0; i < 6; i++) Send(Save(cards[1], OnlineMatchingMode.OmmFree, true, i < 3, t++));
        for (var i = 0; i < 2; i++) Send(Save(cards[2], OnlineMatchingMode.OmmFree, true, true, t++));

        var id = new LeaderboardIdentity(Salt);
        var store = new LeaderboardStore { MinMatches = 5 };
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var r = new InProcessLeaderboardClient(store)
            .SubmitAsync(new LeaderboardSubmission { ServerId = 7, GeneratedUnixMs = now, Entries = Snapshot(id) })
            .GetAwaiter().GetResult();
        Assert.True(r.Ok);
        Assert.Equal(3, r.Accepted);

        var board = store.Board(LeaderboardBoards.Mix);
        Assert.Equal(2, board.Ranked);
        Assert.Equal(new[] { "P0", "P1" }, board.Rows.Select(x => x.Name));
        Assert.Equal(100.0, board.Rows[0].WinRate);
        Assert.Equal(6u, board.Rows[0].Matches);
        Assert.Empty(store.Board(LeaderboardBoards.ClassSolo).Rows);
    }

    // ---------------- Class rate (+0) ----------------

    [Fact]
    public void LoadClassMatchSendsIbRateTables()
    {
        var resp = LoadClassMatch(Config());
        Assert.Equal(1500u, resp.InitialRate);
        Assert.Equal(70, resp.grade_thresholds.Count);              // (4 solo + 3 team classes) x 10 grades
        Assert.Equal(7, resp.class_change_initial_rate.Count);
        Assert.DoesNotContain(resp.grade_thresholds, g => g.TeamType == 1 && g.ClassId == 1); // Pilot is solo-only
        var solo1 = resp.grade_thresholds.Where(g => g.TeamType == 0 && g.ClassId == 1).OrderByDescending(g => g.GradeId).ToList();
        Assert.Equal(Enumerable.Range(1, 10).Reverse().Select(x => (uint)x), solo1.Select(g => g.GradeId));
        Assert.Equal(0u, solo1[0].MinRate);       // grade 10 starts at 0
        Assert.Equal(99999u, solo1[^1].MaxRate);  // grade 1 is open-ended
        for (var i = 1; i < solo1.Count; i++) Assert.Equal(solo1[i - 1].MaxRate + 1, solo1[i].MinRate); // contiguous
        var g5 = solo1.Single(g => g.GradeId == 5);
        Assert.InRange(1500u, g5.MinRate, g5.MaxRate);

        // the fields reach the wire (they were ProtoIgnore'd OverBoost fields before)
        var wire = new Response { Type = MethodType.MthdLoadClassMatch, RequestId = "x", Error = Error.Success, load_class_match = resp };
        using var ms = new MemoryStream();
        ProtoBuf.Serializer.Serialize(ms, wire);
        ms.Position = 0;
        var back = ProtoBuf.Serializer.Deserialize<Response>(ms).load_class_match;
        Assert.Equal(1500u, back.InitialRate);
        Assert.Equal(70, back.grade_thresholds.Count);
    }

    [Fact]
    public void ClassRateTablesCanBeTurnedOff()
    {
        var c = Config();
        c.OnlineMatching.ClassRateTables = false;
        var resp = LoadClassMatch(c);
        Assert.Equal(0u, resp.InitialRate);
        Assert.Empty(resp.grade_thresholds);
        Assert.Empty(resp.class_change_initial_rate);
    }

    private Response.LoadClassMatch LoadClassMatch(CardServerConfig config)
    {
        using var db = NewContext();
        var h = new LoadClassMatchCommandHandler(NullLogger<LoadClassMatchCommandHandler>.Instance, db, Options.Create(config));
        var req = new Request { Type = MethodType.MthdLoadClassMatch, RequestId = "x", load_class_match = new Request.LoadClassMatch { DiskVer = "1" } };
        return h.Handle(new LoadClassMatchCommand(req), CancellationToken.None).GetAwaiter().GetResult().load_class_match;
    }

    [Fact]
    public void ZeroRateChangeStaysByDefaultAndFallbackAppliesTheFormula()
    {
        var a = NewCard("a", "ALPHA");
        var b = NewCard("b", "BRAVO");
        Send(Save(a, OnlineMatchingMode.OmmClass, true, true, 1794730001)); // +0 from the cabinet, fallback off
        using (var db = NewContext())
            Assert.Equal(1500f, db.SoloClassMatchRecordDbSet.Single(x => x.CardId == a.Id).Rate);

        Send(Save(b, OnlineMatchingMode.OmmClass, true, true, 1794730002), Config(fallback: true));
        Send(Save(b, OnlineMatchingMode.OmmClass, true, false, 1794730003), Config(fallback: true));
        using (var db = NewContext())
        {
            // win: 10 * (1 + 2500 / 25000) = 11, loss: -10
            Assert.Equal(1501f, db.SoloClassMatchRecordDbSet.Single(x => x.CardId == b.Id).Rate, 2);
        }

        // a real change from the cabinet is never overridden
        Send(Save(b, OnlineMatchingMode.OmmClass, true, true, 1794730004, before: 1501f, after: 1530f, obtained: 29f), Config(fallback: true));
        using (var db = NewContext())
            Assert.Equal(1530f, db.SoloClassMatchRecordDbSet.Single(x => x.CardId == b.Id).Rate);
        Assert.Equal(11f, SaveVsmOnResultCommandHandler.ClassRateFallbackDelta(true, 2500));
        Assert.Equal(-10f, SaveVsmOnResultCommandHandler.ClassRateFallbackDelta(false, 9000));
    }
}
