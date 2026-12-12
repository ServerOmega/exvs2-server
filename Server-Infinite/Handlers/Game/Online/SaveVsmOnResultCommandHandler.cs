using nue.protocol.exvs;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Cards.Battle;
using ServerInfinite.Persistence;
using MediatR;
using Microsoft.Extensions.Options;
using ServerInfinite.Models.Config;
using ServerInfinite.Commands.SaveBattle;
using ServerInfinite.Commands.SaveBattle.Common;
using ServerInfinite.Commands.SaveBattle.PvP;
using ServerInfinite.Matchmaking;

namespace ServerInfinite.Handlers.Game.Online;

public record SaveVsmOnResultCommand(Request Request) : IRequest<Response>;

/// <summary>
/// Online battle result. Always: result.badge_id (tag 19) -> PlayerLevel.BadgeId, result.obtained_badge_point
/// (tag 69) -> BadgeExp +=, and class rate / class / grade (PersistClassMatchResult).
/// exvs2-lobbies 2026-11-16: with OnlineMatching.PersistOnlineBattleResults (default on) the rest of the result is
/// stored like an offline SaveVsmResult (history, win/loss, stats, per-suit stats, GP/level...), once per battle.
/// </summary>
public class SaveVsmOnResultCommandHandler : IRequestHandler<SaveVsmOnResultCommand, Response>
{
    private readonly ILogger<SaveVsmOnResultCommandHandler> _logger;

    private readonly ServerDbContext _context;

    private readonly CardServerConfig _config;

    private readonly ServerInfinite.Lobbies.FriendPlayedReporter? _played;

    private readonly ServerInfinite.Leaderboards.LeaderboardSubmitter? _leaderboard;

    /// <summary>[2026-11-23 federation trust T0] Watch-only result claim for cross-server rooms (after the save, never changes it).</summary>
    private readonly ServerInfinite.Federation.FederationNode? _fed;

    /// <summary>[2026-11-23 confirmed leaderboard] The card's opaque board key, so the matchmaker can tell which board row
    /// a confirmed match belongs to (stays on this server: never in the signed log, never sent to a peer).</summary>
    private readonly ServerInfinite.Leaderboards.LeaderboardIdentity? _identity;

    private readonly Matchmaker? _mm;

    public SaveVsmOnResultCommandHandler(ILogger<SaveVsmOnResultCommandHandler> logger, ServerDbContext context, IOptions<CardServerConfig> options,
        ServerInfinite.Lobbies.FriendPlayedReporter? played = null, ServerInfinite.Leaderboards.LeaderboardSubmitter? leaderboard = null,
        ServerInfinite.Federation.FederationNode? fed = null, ServerInfinite.Leaderboards.LeaderboardIdentity? identity = null,
        Matchmaker? mm = null)
    {
        _fed = fed;
        _identity = identity;
        _logger = logger;
        _context = context;
        _config = options.Value;
        _played = played;
        _leaderboard = leaderboard;
        _mm = mm;
    }

    public Task<Response> Handle(SaveVsmOnResultCommand request, CancellationToken cancellationToken)
    {
        Request.SaveVsmOnResult save = request.Request.save_vsm_on_result;
        if (save != null) _mm?.NotePairResult(save, ServerInfinite.Handlers.Match.MmsClock.Now);
        if (_config.LogNetworkReport && save?.NetworkReport != null)
            _logger.LogInformation("{Line}", NetworkReportLine(save.PilotId, save.NetworkReport));
        // Waiting-practice CPU fights use a reserved room id; never write match/result/stats/leaderboard.
        if (save?.Result != null && Matchmaker.IsWaitingPracticeRoomId(save.Result.RoomId))
        {
            _logger.LogInformation("SaveVsmOnResult ignored practice room={RoomId} (no stats or leaderboard)", save.Result.RoomId);
            _mm?.NotePracticeResult(save.Result.RoomId);
            return Task.FromResult(new Response
            {
                Type = request.Request.Type,
                RequestId = request.Request.RequestId,
                Error = Error.Success,
                save_vsm_on_result = new Response.SaveVsmOnResult()
            });
        }
        if (save != null && save.Result != null && !string.IsNullOrEmpty(save.SessionId))
        {
            string sessionId = save.SessionId;
            long pilotId = save.PilotId;
            var cardProfile = _context.CardProfiles.FirstOrDefault(x => x.SessionId == sessionId && x.Id == ServerInfinite.Matchmaking.PilotId.ToLocalOrUnmatched(pilotId));
            if (cardProfile != null)
            {
                _logger.LogInformation("SaveVsmOnResult CardId={CardId} badge_id={BadgeId} badge_point={Point}", cardProfile.Id, save.Result.BadgeId, save.Result.ObtainedBadgePoint);
                if (_config.OnlineMatching.PersistOnlineBattleResults)
                {
                    lock (OnlineBattleResults.Gate)
                    {
                        SaveFullResult(cardProfile, save);
                    }
                }
                else
                {
                    SaveBadgeAndClass(cardProfile, save);
                    _context.SaveChanges();
                }
                // exvs2-lobbies 2026-11-16: global leaderboards (Class / Mix): snapshot to the matchmaker shortly after
                if (save.Result.OnlineMatchingMode is OnlineMatchingMode.OmmClass or OnlineMatchingMode.OmmFree)
                    _leaderboard?.ResultSaved();
                // exvs2-lobbies 2026-11-15: friends' last played (partner + foes; background, after this reply)
                _played?.Report(ServerInfinite.Matchmaking.PilotId.Wire(cardProfile.Id), save.Result.Partner, save.Result.Foes, "SaveVsmOnResult");
                ClaimForWatch(cardProfile.Id, save);
            }
        }
        return Task.FromResult(new Response
        {
            Type = request.Request.Type,
            RequestId = request.Request.RequestId,
            Error = Error.Success,
            save_vsm_on_result = new Response.SaveVsmOnResult()
        });
    }

    /// <summary>[2026-11-23 federation trust T0] Cross-server rooms (and, with the confirmed leaderboard, this matchmaker's own
    /// rooms): queue a claim (who won, by this card's own save, plus the human pilots its game reported). Runs after the
    /// save is done, never throws, never touches the database; a retried save is deduped.</summary>
    private void ClaimForWatch(int cardId, Request.SaveVsmOnResult save)
    {
        if (_fed?.Watch is not { } watch || save.Result is null || !watch.Watches(save.Result.RoomId)) return;
        try
        {
            var r = save.Result;
            var seen = r.Foes.Where(f => f.CpuFlag == 0).Select(f => f.PilotId).ToList();
            if (r.Partner is { CpuFlag: 0 } p) seen.Add(p.PilotId);
            _fed.ResultSaved(ServerInfinite.Matchmaking.PilotId.Wire(cardId), r.RoomId, r.WinFlag,
                ServerInfinite.Federation.FedResultWatch.ResultHash(r.RoomId, r.PlayedAt, r.MstMobileSuitId, r.WinFlag, (int)r.OnlineMatchingMode),
                RowOf(cardId, r.OnlineMatchingMode, save.ShuffleFlag), seen);
        }
        catch (Exception e)
        {
            _logger.LogDebug("matchlog: claim not queued ({Error})", e.GetType().Name);
        }
    }

    /// <summary>[confirmed leaderboard] Which board row this result moves (Class solo / team, Mix), or null (no board).</summary>
    private ServerInfinite.Matchmaking.LeaderboardRowRef? RowOf(int cardId, OnlineMatchingMode mode, bool shuffle)
    {
        if (_identity is null) return null;
        var board = mode switch
        {
            OnlineMatchingMode.OmmClass => shuffle ? ServerInfinite.Matchmaking.LeaderboardBoards.ClassSolo : ServerInfinite.Matchmaking.LeaderboardBoards.ClassTeam,
            OnlineMatchingMode.OmmFree => ServerInfinite.Matchmaking.LeaderboardBoards.Mix,
            _ => null,
        };
        return board is null ? null
            : ServerInfinite.Matchmaking.LeaderboardRowRef.Clean((uint)Math.Max(1, ServerInfinite.Matchmaking.PilotId.ServerId), _identity.KeyFor(cardId), board);
    }

    /// <summary>Previous behaviour (and the fallback): badge exp / badge, then the class-match rate / class / grade.
    /// Returns true when the class persistence counted this battle in the class win/loss record.</summary>
    private bool SaveBadgeAndClass(CardProfile cardProfile, Request.SaveVsmOnResult save)
    {
        // exp delta first, then the reported badge (a badge change may reset exp, see SaveBadgeCommand).
        SaveBadgeCommand badge = new SaveBadgeCommand(_context, _config, _logger);
        badge.Save(cardProfile, save.Result.ObtainedBadgePoint);
        badge.ApplyReportedBadge(cardProfile, save.Result.BadgeId, "SaveVsmOnResult");
        return _config.OnlineMatching.PersistClassMatchResult && SaveClassMatchResult(cardProfile, save);
    }

    /// <summary>
    /// exvs2-lobbies 2026-11-16 (OnlineMatching.PersistOnlineBattleResults): store the online result like the offline
    /// SaveVsmResult does: battle history, win/loss, player statistics, per-suit statistics, burst-type statistics,
    /// challenge counters, and (PersistOnlineProgress) GP / level / navigator / mastery / team points.
    /// A retry of a result already stored (same card, room_id, played_at, suit, mode) changes nothing.
    /// Runs in one transaction; if the battle part fails, only the badge + class part is kept (old behaviour).
    /// </summary>
    private void SaveFullResult(CardProfile cardProfile, Request.SaveVsmOnResult save)
    {
        var result = save.Result;
        var now = DateTime.UtcNow;
        var key = OnlineBattleResults.Key(cardProfile.Id, result);
        var mode = OnlineBattleResults.BattleModeFor(result.OnlineMatchingMode, save.ShuffleFlag);
        if (IsDuplicate(cardProfile, result, key, mode, now))
        {
            _logger.LogInformation("SaveVsmOnResult duplicate ignored CardId={CardId} room={RoomId} played_at={PlayedAt} mode={Mode}",
                cardProfile.Id, result.RoomId, result.PlayedAt, mode);
            return;
        }

        var cardId = cardProfile.Id;
        using (var tx = _context.Database.BeginTransaction())
        {
            try
            {
                var classCounted = SaveBadgeAndClass(cardProfile, save);
                SaveBattle(cardProfile, save, classCounted);
                _context.SaveChanges();
                tx.Commit();
                OnlineBattleResults.Remember(key, now);
                _logger.LogInformation("SaveVsmOnResult stored CardId={CardId} mode={Mode} room={RoomId} win={Win} suit={Suit} progress={Progress}",
                    cardId, mode, result.RoomId, result.WinFlag, result.MstMobileSuitId, _config.OnlineMatching.PersistOnlineProgress);
                return;
            }
            catch (Exception e)
            {
                tx.Dispose();   // an uncommitted transaction is undone on dispose
                _context.ChangeTracker.Clear();
                _logger.LogWarning("SaveVsmOnResult battle save failed for CardId={CardId} mode={Mode} ({Error}); keeping badge + class only",
                    cardId, mode, e.GetType().Name + ": " + e.Message);
            }
        }

        var reloaded = _context.CardProfiles.FirstOrDefault(x => x.Id == cardId);
        if (reloaded != null)
        {
            SaveBadgeAndClass(reloaded, save);
            _context.SaveChanges();
        }
    }

    private bool IsDuplicate(CardProfile cardProfile, Request.SaveVsmOnResult.PlayResultGroup result, string key, string mode, DateTime now)
    {
        if (OnlineBattleResults.SeenRecently(key, now))
        {
            return true;
        }
        if (result.PlayedAt == 0)
        {
            return false; // no timestamp: only the in-memory key can tell a retry from a new battle
        }
        var playedAt = result.PlayedAt;
        var suit = result.MstMobileSuitId;
        return _context.BattleHistoryDbSet.Any(x => x.CardId == cardProfile.Id && x.PlayedAt == playedAt
                                                    && x.BattleMode == mode && x.BattleSelf.MobileSuitId == suit);
    }

    private void SaveBattle(CardProfile cardProfile, Request.SaveVsmOnResult save, bool classCounted)
    {
        var battleResultContext = OnlineBattleResults.ToContext(save);
        var commands = new List<ISaveBattleDataCommand>();
        if (_config.OnlineMatching.PersistOnlineProgress)
        {
            commands.Add(new SaveGpCommand(_context));
            commands.Add(new SavePlayerLevelCommand(_context));
            commands.Add(new SaveNaviCommand(_context));
            commands.Add(new SaveMobileSuitMasteryCommand(_context));
            commands.Add(new SaveTeamCommand(_context));
        }
        commands.Add(new SaveOnlineWinLossRecordCommand(_context, classCounted));
        commands.Add(new SavePlayerStatisticCommand(_context));
        commands.Add(new SaveChallengeMissionDataCommand(_context));
        commands.Add(new SaveMobileSuitTrackerStatCommand(_context));
        commands.Add(new SaveBurstTypeCommand(_context));
        commands.Add(new SaveBattleHistoryCommand(_context));
        commands.Add(new RemovePreBattleHistoryCommand(_context));
        commands.ForEach(command => command.Save(cardProfile, battleResultContext));
    }

    /// <summary>
    /// exvs2-lobbies / EXPERIMENTAL (untested with the real game): Class Match G (OMM_CLASS) results.
    /// The cabinet computes the new rate/grade/class itself and uploads them; the server only stores them and
    /// returns them in the next PreLoadCard (rate_*, class_id_*, grade_*, class_*_win/lose).
    /// shuffle_flag = solo (shuffle) class record, otherwise the team record.
    /// </summary>
    private bool SaveClassMatchResult(CardProfile cardProfile, Request.SaveVsmOnResult save)
    {
        var result = save.Result;
        if (result.OnlineMatchingMode != OnlineMatchingMode.OmmClass || result.class_match_result == null)
        {
            return false;
        }
        var cmr = result.class_match_result;
        var solo = save.ShuffleFlag;
        BaseClassMatchRecord? record = solo
            ? _context.SoloClassMatchRecordDbSet.FirstOrDefault(x => x.CardProfile == cardProfile)
            : _context.TeamClassMatchRecordDbSet.FirstOrDefault(x => x.CardProfile == cardProfile);
        if (record == null)
        {
            _logger.LogWarning("SaveVsmOnResult class match: no {Kind} class record for card {CardId}", solo ? "solo" : "team", cardProfile.Id);
            return false;
        }

        var newClass = solo ? cmr.ClassIdSolo : cmr.ClassIdTeam;
        var rate = cmr.AfterRate;
        if (!float.IsFinite(rate) || rate < 0f || rate > 100000f)
        {
            _logger.LogWarning("SaveVsmOnResult class match: ignoring implausible after_rate {Rate}", rate);
            rate = record.Rate;
        }

        var fallback = "";
        if (_config.OnlineMatching.ClassRateServerFallback && cmr.ObtainedRate == 0f && cmr.AfterRate == cmr.BeforeRate)
        {
            // exvs2-lobbies 2026-11-16: the cabinet did not move the rate; apply upstream's documented formula.
            var delta = ClassRateFallbackDelta(result.WinFlag, result.ResultScore);
            rate = Math.Max(0f, record.Rate + delta);
            fallback = $" server-fallback {delta:+0.##;-0.##}";
        }

        if (newClass is >= 1 and <= 4)
        {
            record.ClassChangeStatus = newClass > record.ClassId ? 1u : newClass < record.ClassId ? 2u : 0u;
            record.ClassId = newClass;
        }
        record.Rate = rate;
        if (cmr.GradeId is >= 1 and <= 10)
        {
            record.Grade = cmr.GradeId;
        }
        record.WeeklyTotalBattleCount++;
        if (result.WinFlag)
        {
            record.WeeklyTotalWinCount++;
        }

        var counted = false;
        var winLoss = _context.WinLossRecordDbSet.FirstOrDefault(x => x.CardProfile == cardProfile);
        if (winLoss != null)
        {
            counted = true;
            if (solo)
            {
                if (result.WinFlag) winLoss.ClassSoloWin++; else winLoss.ClassSoloLose++;
            }
            else
            {
                if (result.WinFlag) winLoss.ClassTeamWin++; else winLoss.ClassTeamLose++;
            }
        }

        _logger.LogInformation(
            "SaveVsmOnResult class match card={CardId} {Kind} room={RoomId} win={Win} class={Class} grade={Grade} rate {Before}->{After} ({Obtained:+0.##;-0.##}){Fallback}",
            cardProfile.Id, solo ? "solo" : "team", result.RoomId, result.WinFlag, record.ClassId, cmr.GradeId,
            cmr.BeforeRate, record.Rate, cmr.ObtainedRate, fallback);
        return counted;
    }

    /// <summary>exvs2-lobbies 2026-11-16 (OnlineMatching.ClassRateServerFallback): win +10 * (1 + score / 25000),
    /// loss -10 (LoadClassMatch ConstantRate / WinScoreCoefficient).</summary>
    public static float ClassRateFallbackDelta(bool win, uint score)
    {
        const float constantRate = 10f, winScoreCoefficient = 25000f;
        return win ? MathF.Round(constantRate * (1f + score / winScoreCoefficient), 2) : -constantRate;
    }

    /// <summary>exvs2-lobbies: one log line per SaveVsmOnResult.network_report (no card data in it).</summary>
    public static string NetworkReportLine(uint pilotId, NetworkReport n) =>
        $"NETREPORT pilot={pilotId} input_delay={n.BattlePadInputDelayFrame}f start_delay={n.BattleStartDelayFrame}f " +
        $"delay_src={n.DelaySrcFlag} paused={n.TotalPosedNum}x/{n.TotalPosedFrame}f pcbs=[" +
        string.Join(" ", n.PcbDatas.Select(p =>
            $"{p.PcbSerial}@{p.LocId}:rtt={p.Rtt}ms,max={p.MaxRtt}ms,loss={p.PacketLostRate:0.###}")) + "]";
}
