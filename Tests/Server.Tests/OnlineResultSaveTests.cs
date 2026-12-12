using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using nue.protocol.exvs;
using ServerInfinite.Handlers.Game.Online;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Config;
using ServerInfinite.Persistence;
using WebUIInfinite.Shared.Dto.Enum;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Server.Tests;

/// <summary>
/// exvs2-lobbies 2026-11-16: SaveVsmOnResult (online battle result) is stored like an offline SaveVsmResult:
/// battle history, win/loss, player and per-suit statistics, GP/level; once per battle; behind config flags.
/// </summary>
public sealed class OnlineResultSaveTests : IDisposable
{
    private static readonly uint StartGp = new CardProfile().Gp;
    private static readonly float StartRate = new ServerInfinite.Models.Cards.Battle.SoloClassMatchRecord().Rate;
    private readonly SqliteConnection _connection;
    private readonly ServerDbContext _db;

    public OnlineResultSaveTests()
    {
        OnlineBattleResults.ResetForTests();
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _db = NewContext();
        _db.Database.Migrate();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private ServerDbContext NewContext() =>
        new(new DbContextOptionsBuilder<ServerDbContext>().UseSqlite(_connection).Options);

    private CardProfile NewCard(string session = "sess-a", string name = "PILOT-A")
    {
        var card = new CardProfile
        {
            AccessCode = "test-" + session,
            ChipId = "test-" + session,
            SessionId = session,
            UserName = name,
            IsNewCard = false,
            DistinctTeamFormationToken = Guid.NewGuid().ToString("n")[..16],
        };
        _db.CardProfiles.Add(card);
        // like PreLoadCard: SaveChangesAsync (the sync SaveChanges override stamps BaseEntity times and does not
        // accept the non-BaseEntity rows a new card creates)
        _db.SaveChangesAsync().GetAwaiter().GetResult();
        return card;
    }

    private static CardServerConfig Config(bool online = true, bool progress = true, bool classPersist = true)
    {
        var c = new CardServerConfig { LogNetworkReport = false };
        c.OnlineMatching.PersistOnlineBattleResults = online;
        c.OnlineMatching.PersistOnlineProgress = progress;
        c.OnlineMatching.PersistClassMatchResult = classPersist;
        return c;
    }

    private static Request SaveRequest(CardProfile card, OnlineMatchingMode mode, bool shuffle, bool win,
        uint roomId = 7, ulong playedAt = 1794730125, uint suit = 313, bool humanPartner = true, bool withClass = false)
    {
        var result = new Request.SaveVsmOnResult.PlayResultGroup
        {
            PlayedAt = playedAt,
            WinFlag = win,
            VsElapsedTime = 108,
            StageId = 5,
            MstMobileSuitId = suit,
            SkillPointMobileSuitId = suit,
            ResultScore = 1200,
            ResultOrder = 1,
            LevelId = 3,
            PlayerLevelId = 3,
            LevelExp = 10,
            Gp = 150,
            GivenDamage = 900,
            TakenDamage = 1540,
            Burst = 1,
            BurstType = 1,
            BurstGivenDamage = 200,
            ComboGivenDamage = 300,
            ConsecutiveWin = win ? 2u : 0u,
            RoomId = roomId,
            OnlineMatchingMode = mode,
            BadgeId = 1,
        };
        if (humanPartner)
            result.Partner = new AdversaryManGroup { PilotId = 2_000_123, CpuFlag = 0, MstMobileSuitId = 401, PlayerLevelId = 5 };
        else
            result.Partner = new AdversaryManGroup { PilotId = 0, CpuFlag = 1, MstMobileSuitId = 402 };
        result.Foes.Add(new AdversaryManGroup { PilotId = 3_000_456, CpuFlag = 0, MstMobileSuitId = 332, DownNum = 1 });
        result.Foes.Add(new AdversaryManGroup { PilotId = 0, CpuFlag = 1, MstMobileSuitId = 333, DownNum = 1 });
        result.PlayerBattleLogs.Add(new WarSituationGroup { Frame = 3679, Status = 1 });
        if (withClass || mode == OnlineMatchingMode.OmmClass)
        {
            result.class_match_result = new Request.SaveVsmOnResult.PlayResultGroup.ClassMatchResult
            {
                ClassIdSolo = 2, ClassIdTeam = 2, BeforeRate = 1500f, AfterRate = win ? 1520f : 1485f,
                ObtainedRate = win ? 20f : -15f, GradeId = 3,
            };
        }
        return new Request
        {
            Type = MethodType.MthdSaveVsmOnResult,
            RequestId = "test",
            save_vsm_on_result = new Request.SaveVsmOnResult
            {
                PilotId = (uint)card.Id,
                SessionId = card.SessionId,
                ShuffleFlag = shuffle,
                Result = result,
            },
        };
    }

    private void Send(Request request, CardServerConfig config)
    {
        // a fresh DbContext per request, like the per-request scope in the server
        using var db = NewContext();
        var handler = new SaveVsmOnResultCommandHandler(NullLogger<SaveVsmOnResultCommandHandler>.Instance, db,
            Options.Create(config));
        var response = handler.Handle(new SaveVsmOnResultCommand(request), CancellationToken.None).GetAwaiter().GetResult();
        Assert.Equal(Error.Success, response.Error);
        Assert.NotNull(response.save_vsm_on_result);
    }

    private (int history, uint totalWin, uint totalLose) Totals(CardProfile card)
    {
        using var db = NewContext();
        var wl = db.WinLossRecordDbSet.Single(x => x.CardId == card.Id);
        return (db.BattleHistoryDbSet.Count(x => x.CardId == card.Id), wl.TotalWin, wl.TotalLose);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task PairDiagnosticObservesIncomingResultWithoutChangingEmptySuccess(bool win, bool sinkFails)
    {
        var lines = new List<string>();
        var mm = new ServerInfinite.Matchmaking.Matchmaker
        {
            Log = line =>
            {
                if (!line.StartsWith("PAIR-DIAG ", StringComparison.Ordinal)) return;
                lines.Add(line);
                if (sinkFails) throw new InvalidOperationException("synthetic diagnostics sink failure");
            },
        };
        var handler = new SaveVsmOnResultCommandHandler(NullLogger<SaveVsmOnResultCommandHandler>.Instance, _db,
            Options.Create(Config()), mm: mm);
        var req = new Request
        {
            Type = MethodType.MthdSaveVsmOnResult, RequestId = "synthetic-request",
            save_vsm_on_result = new Request.SaveVsmOnResult
            {
                SessionId = "", PilotId = 123456,
                Result = new Request.SaveVsmOnResult.PlayResultGroup { RoomId = 123, WinFlag = win },
            },
        };
        var response = await handler.Handle(new SaveVsmOnResultCommand(req), CancellationToken.None);
        Assert.Equal(Error.Success, response.Error);
        Assert.Equal(req.RequestId, response.RequestId);
        Assert.NotNull(response.save_vsm_on_result);
        using var ev = System.Text.Json.JsonDocument.Parse(Assert.Single(lines)["PAIR-DIAG ".Length..]);
        Assert.Equal("result", ev.RootElement.GetProperty("event").GetString());
        Assert.Equal(win, ev.RootElement.GetProperty("win").GetBoolean());
        Assert.Equal("unknown", ev.RootElement.GetProperty("identity_link").GetString());
        Assert.Equal("observed-not-persistence-ack", ev.RootElement.GetProperty("decision").GetString());
        Assert.Empty(_db.BattleHistoryDbSet);
    }

    [Fact]
    public void BattleModeMapping()
    {
        Assert.Equal(BattleModeConstant.ClassMatchSolo, OnlineBattleResults.BattleModeFor(OnlineMatchingMode.OmmClass, true));
        Assert.Equal(BattleModeConstant.ClassMatchTeam, OnlineBattleResults.BattleModeFor(OnlineMatchingMode.OmmClass, false));
        Assert.Equal(BattleModeConstant.FreeSolo, OnlineBattleResults.BattleModeFor(OnlineMatchingMode.OmmFree, true));
        Assert.Equal(BattleModeConstant.FreeTeam, OnlineBattleResults.BattleModeFor(OnlineMatchingMode.OmmFree, false));
        Assert.Equal(BattleModeConstant.FesSolo, OnlineBattleResults.BattleModeFor(OnlineMatchingMode.OmmFes, true));
        Assert.Equal(BattleModeConstant.FesTeam, OnlineBattleResults.BattleModeFor(OnlineMatchingMode.OmmFes, false));
        Assert.Equal(BattleModeConstant.OnlineOtherSolo, OnlineBattleResults.BattleModeFor(OnlineMatchingMode.OmmPrivate, true));
        Assert.Equal(BattleModeConstant.OnlineOtherTeam, OnlineBattleResults.BattleModeFor(OnlineMatchingMode.OmmLocal, false));
    }

    [Fact]
    public void ClassSoloWinIsStoredOnceWithRateAndHistory()
    {
        var card = NewCard();
        Send(SaveRequest(card, OnlineMatchingMode.OmmClass, shuffle: true, win: true), Config());

        using var db = NewContext();
        var wl = db.WinLossRecordDbSet.Single(x => x.CardId == card.Id);
        Assert.Equal(1u, wl.TotalWin);
        Assert.Equal(0u, wl.TotalLose);
        Assert.Equal(1u, wl.ClassSoloWin); // counted once (class persistence), not again by the online W/L command
        Assert.Equal(0u, wl.ClassTeamWin);
        var solo = db.SoloClassMatchRecordDbSet.Single(x => x.CardId == card.Id);
        Assert.Equal(1520f, solo.Rate);
        Assert.Equal(2u, solo.ClassId);
        Assert.Equal(3u, solo.Grade);
        Assert.Equal(1u, solo.WeeklyTotalBattleCount);

        var h = db.BattleHistoryDbSet.Include(x => x.BattleSelf).Include(x => x.Ally).Include(x => x.Targets)
            .Single(x => x.CardId == card.Id);
        Assert.Equal(BattleModeConstant.ClassMatchSolo, h.BattleMode);
        Assert.True(h.IsWin);
        Assert.Equal(1794730125ul, h.PlayedAt);
        Assert.Equal(108u, h.ElapsedSeconds);
        Assert.Equal(900u, h.GivenDamage);
        Assert.Equal(1540u, h.TakenDamage);
        Assert.Equal(313u, h.BattleSelf.MobileSuitId);
        Assert.Equal("PILOT-A", h.BattleSelf.PlayerName);
        Assert.NotNull(h.Ally);
        Assert.Equal(401u, h.Ally!.MobileSuitId);
        Assert.Single(h.Targets); // the CPU foe is not listed, as offline

        var suit = db.MobileSuitPvPStatisticDbSet.Single(x => x.CardId == card.Id && x.MstMobileSuitId == 313);
        Assert.Equal(1u, suit.TotalBattleCount);
        Assert.Equal(1u, suit.TotalWinCount);
        Assert.Equal(900u, suit.TotalGivenDamage);
        var stats = db.PlayerBattleStatisticDbSet.Single(x => x.CardId == card.Id);
        Assert.Equal(900u, stats.TotalGivenDamage);
        Assert.Equal(1u, stats.TotalEnemyDefeatedCount);

        var profile = db.CardProfiles.Single(x => x.Id == card.Id);
        Assert.Equal(StartGp + 150u, profile.Gp);
        Assert.Equal(10u, db.PlayerLevelDbSet.Single(x => x.CardId == card.Id).PlayerExp);
        Assert.Equal(1u, db.MobileSuitUsageDbSet.Single(x => x.CardId == card.Id && x.MstMobileSuitId == 313).MsUsedNum);
    }

    [Fact]
    public void ClassTeamLossGoesToTheTeamRecord()
    {
        var card = NewCard();
        Send(SaveRequest(card, OnlineMatchingMode.OmmClass, shuffle: false, win: false), Config());

        using var db = NewContext();
        var wl = db.WinLossRecordDbSet.Single(x => x.CardId == card.Id);
        Assert.Equal(0u, wl.TotalWin);
        Assert.Equal(1u, wl.TotalLose);
        Assert.Equal(1u, wl.ClassTeamLose);
        Assert.Equal(0u, wl.ClassSoloLose);
        Assert.Equal(1485f, db.TeamClassMatchRecordDbSet.Single(x => x.CardId == card.Id).Rate);
        Assert.Equal(0u, db.SoloClassMatchRecordDbSet.Single(x => x.CardId == card.Id).WeeklyTotalBattleCount);
        Assert.Equal(BattleModeConstant.ClassMatchTeam, db.BattleHistoryDbSet.Single(x => x.CardId == card.Id).BattleMode);
    }

    [Fact]
    public void ClassWinLossIsCountedByTheOnlineSaveWhenClassPersistenceIsOff()
    {
        var card = NewCard();
        Send(SaveRequest(card, OnlineMatchingMode.OmmClass, shuffle: true, win: true), Config(classPersist: false));

        using var db = NewContext();
        var wl = db.WinLossRecordDbSet.Single(x => x.CardId == card.Id);
        Assert.Equal(1u, wl.ClassSoloWin);
        Assert.Equal(1u, wl.TotalWin);
        Assert.Equal(StartRate, db.SoloClassMatchRecordDbSet.Single(x => x.CardId == card.Id).Rate); // rate untouched
    }

    [Fact]
    public void MixMatchCountsAsFree()
    {
        var card = NewCard();
        Send(SaveRequest(card, OnlineMatchingMode.OmmFree, shuffle: true, win: true), Config());
        Send(SaveRequest(card, OnlineMatchingMode.OmmFree, shuffle: false, win: false, playedAt: 1794730400, humanPartner: false), Config());

        using var db = NewContext();
        var wl = db.WinLossRecordDbSet.Single(x => x.CardId == card.Id);
        Assert.Equal(1u, wl.FreeWin);
        Assert.Equal(1u, wl.FreeLose);
        Assert.Equal(1u, wl.TotalWin);
        Assert.Equal(1u, wl.TotalLose);
        Assert.Equal(0u, wl.ClassSoloWin + wl.ClassTeamWin + wl.ShuffleWin + wl.TeamWin);
        var modes = db.BattleHistoryDbSet.Where(x => x.CardId == card.Id).OrderBy(x => x.Id).Select(x => x.BattleMode).ToList();
        Assert.Equal(new[] { BattleModeConstant.FreeSolo, BattleModeConstant.FreeTeam }, modes);
        var second = db.BattleHistoryDbSet.Include(x => x.Ally).OrderBy(x => x.Id).Last(x => x.CardId == card.Id);
        Assert.Null(second.Ally); // CPU partner is not stored as an ally
        Assert.Equal(StartRate, db.SoloClassMatchRecordDbSet.Single(x => x.CardId == card.Id).Rate); // no class data
        Assert.Equal(2u, db.MobileSuitPvPStatisticDbSet.Single(x => x.CardId == card.Id && x.MstMobileSuitId == 313).TotalBattleCount);
    }

    [Fact]
    public void FesCountsAsFes()
    {
        var card = NewCard();
        Send(SaveRequest(card, OnlineMatchingMode.OmmFes, shuffle: true, win: true, humanPartner: false), Config());

        using var db = NewContext();
        var wl = db.WinLossRecordDbSet.Single(x => x.CardId == card.Id);
        Assert.Equal(1u, wl.FesWin);
        Assert.Equal(1u, wl.TotalWin);
        Assert.Equal(BattleModeConstant.FesSolo, db.BattleHistoryDbSet.Single(x => x.CardId == card.Id).BattleMode);
    }

    [Fact]
    public void OtherOnlineModesOnlyCountInTotals()
    {
        var card = NewCard();
        Send(SaveRequest(card, OnlineMatchingMode.OmmPrivate, shuffle: false, win: true), Config());

        using var db = NewContext();
        var wl = db.WinLossRecordDbSet.Single(x => x.CardId == card.Id);
        Assert.Equal(1u, wl.TotalWin);
        Assert.Equal(0u, wl.FreeWin + wl.FesWin + wl.ClassSoloWin + wl.ClassTeamWin + wl.ShuffleWin + wl.TeamWin);
        Assert.Equal(BattleModeConstant.OnlineOtherTeam, db.BattleHistoryDbSet.Single(x => x.CardId == card.Id).BattleMode);
    }

    [Fact]
    public void RetryOfTheSameResultIsIgnored()
    {
        var card = NewCard();
        var config = Config();
        Send(SaveRequest(card, OnlineMatchingMode.OmmClass, shuffle: true, win: true), config);
        Send(SaveRequest(card, OnlineMatchingMode.OmmClass, shuffle: true, win: true), config);
        // after a card-server restart the in-memory key is gone; the stored history still identifies the battle
        OnlineBattleResults.ResetForTests();
        Send(SaveRequest(card, OnlineMatchingMode.OmmClass, shuffle: true, win: true), config);

        Assert.Equal((1, 1u, 0u), Totals(card));
        using var db = NewContext();
        Assert.Equal(1u, db.WinLossRecordDbSet.Single(x => x.CardId == card.Id).ClassSoloWin);
        Assert.Equal(1u, db.SoloClassMatchRecordDbSet.Single(x => x.CardId == card.Id).WeeklyTotalBattleCount);
        Assert.Equal(StartGp + 150u, db.CardProfiles.Single(x => x.Id == card.Id).Gp);
        Assert.Equal(1u, db.MobileSuitPvPStatisticDbSet.Single(x => x.CardId == card.Id).TotalBattleCount);
    }

    [Fact]
    public void RetryWithoutTimestampIsIgnoredWhileTheServerRuns()
    {
        var card = NewCard();
        Send(SaveRequest(card, OnlineMatchingMode.OmmFree, shuffle: true, win: true, playedAt: 0), Config());
        Send(SaveRequest(card, OnlineMatchingMode.OmmFree, shuffle: true, win: true, playedAt: 0), Config());
        Assert.Equal((1, 1u, 0u), Totals(card));
    }

    [Fact]
    public void DifferentBattlesInTheSameRoomAreBothStored()
    {
        var card = NewCard();
        Send(SaveRequest(card, OnlineMatchingMode.OmmFree, shuffle: true, win: true, playedAt: 1794730125), Config());
        Send(SaveRequest(card, OnlineMatchingMode.OmmFree, shuffle: true, win: false, playedAt: 1794730460), Config());
        Assert.Equal((2, 1u, 1u), Totals(card));
    }

    [Fact]
    public void TwoCardsInTheSameBattleAreStoredSeparately()
    {
        var a = NewCard("sess-a", "PILOT-A");
        var b = NewCard("sess-b", "PILOT-B");
        Send(SaveRequest(a, OnlineMatchingMode.OmmFree, shuffle: false, win: true), Config());
        Send(SaveRequest(b, OnlineMatchingMode.OmmFree, shuffle: false, win: true), Config());
        Assert.Equal((1, 1u, 0u), Totals(a));
        Assert.Equal((1, 1u, 0u), Totals(b));
    }

    [Fact]
    public void FlagOffKeepsThePreviousBehaviour()
    {
        var card = NewCard();
        var config = Config(online: false);
        Send(SaveRequest(card, OnlineMatchingMode.OmmClass, shuffle: true, win: true), config);
        Send(SaveRequest(card, OnlineMatchingMode.OmmFree, shuffle: true, win: true, playedAt: 1794730400), config);

        using var db = NewContext();
        Assert.Equal(0, db.BattleHistoryDbSet.Count(x => x.CardId == card.Id));
        var wl = db.WinLossRecordDbSet.Single(x => x.CardId == card.Id);
        Assert.Equal(1u, wl.ClassSoloWin); // class persistence as before
        Assert.Equal(0u, wl.TotalWin);
        Assert.Equal(0u, wl.FreeWin);
        Assert.Equal(1520f, db.SoloClassMatchRecordDbSet.Single(x => x.CardId == card.Id).Rate);
        Assert.Equal(StartGp, db.CardProfiles.Single(x => x.Id == card.Id).Gp);
        Assert.Empty(db.MobileSuitPvPStatisticDbSet.Where(x => x.CardId == card.Id));
    }

    [Fact]
    public void ProgressFlagOffStoresStatsButNoGpOrExp()
    {
        var card = NewCard();
        Send(SaveRequest(card, OnlineMatchingMode.OmmFree, shuffle: true, win: true), Config(progress: false));

        using var db = NewContext();
        Assert.Equal(1, db.BattleHistoryDbSet.Count(x => x.CardId == card.Id));
        Assert.Equal(StartGp, db.CardProfiles.Single(x => x.Id == card.Id).Gp);
        Assert.Equal(0u, db.PlayerLevelDbSet.Single(x => x.CardId == card.Id).PlayerExp);
        Assert.Empty(db.MobileSuitUsageDbSet.Where(x => x.CardId == card.Id));
        Assert.Equal(1u, db.WinLossRecordDbSet.Single(x => x.CardId == card.Id).FreeWin);
    }

    [Fact]
    public void UnknownSessionChangesNothing()
    {
        var card = NewCard();
        var request = SaveRequest(card, OnlineMatchingMode.OmmFree, shuffle: true, win: true);
        request.save_vsm_on_result.SessionId = "someone-else";
        Send(request, Config());
        Assert.Equal((0, 0u, 0u), Totals(card));
    }

    [Fact]
    public void BattleSaveFailureUndoesBattlePartAndKeepsBadgeAndClassOnly()
    {
        var card = NewCard();
        using (var db = NewContext())
        {
            // a damaged card without its statistics row: SavePlayerStatisticCommand throws
            db.PlayerBattleStatisticDbSet.RemoveRange(db.PlayerBattleStatisticDbSet.Where(x => x.CardId == card.Id));
            db.SaveChangesAsync().GetAwaiter().GetResult();
        }
        Send(SaveRequest(card, OnlineMatchingMode.OmmClass, shuffle: true, win: true), Config());

        using var check = NewContext();
        Assert.Equal(0, check.BattleHistoryDbSet.Count(x => x.CardId == card.Id));
        Assert.Equal(StartGp, check.CardProfiles.Single(x => x.Id == card.Id).Gp); // GP undone
        var wl = check.WinLossRecordDbSet.Single(x => x.CardId == card.Id);
        Assert.Equal(0u, wl.TotalWin);
        Assert.Equal(1u, wl.ClassSoloWin); // the class part (old behaviour) is still stored, once
        Assert.Equal(1520f, check.SoloClassMatchRecordDbSet.Single(x => x.CardId == card.Id).Rate);
        Assert.Equal(1u, check.SoloClassMatchRecordDbSet.Single(x => x.CardId == card.Id).WeeklyTotalBattleCount);
    }

    [Fact]
    public void WaitingPracticeRoomResultIsIgnoredWithNoStats()
    {
        var card = NewCard();
        Send(SaveRequest(card, OnlineMatchingMode.OmmClass, shuffle: false, win: true,
            roomId: 0x7F000001u), Config());
        Assert.Equal((0, 0u, 0u), Totals(card));
        using var db = NewContext();
        Assert.Equal(0, db.BattleHistoryDbSet.Count(x => x.CardId == card.Id));
        Assert.False(db.SoloClassMatchRecordDbSet.Any(x => x.CardId == card.Id) &&
            db.SoloClassMatchRecordDbSet.Single(x => x.CardId == card.Id).WeeklyTotalBattleCount > 0);
        // class record may exist as an empty seed row from card create; win/rate must be unchanged
        if (db.TeamClassMatchRecordDbSet.Any(x => x.CardId == card.Id))
        {
            var team = db.TeamClassMatchRecordDbSet.Single(x => x.CardId == card.Id);
            Assert.Equal(0u, team.WeeklyTotalBattleCount);
        }
    }

}
