using nue.protocol.exvs;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Cards.Battle;
using ServerInfinite.Persistence;
using MediatR;
using Microsoft.Extensions.Options;
using ServerInfinite.Models.Config;
using ServerInfinite.Commands.SaveBattle.Common;

namespace ServerInfinite.Handlers.Game.Online;

public record SaveVsmOnResultCommand(Request Request) : IRequest<Response>;

/// <summary>
/// Online battle result. Only the badge part is stored (the rest was never implemented):
/// result.badge_id (tag 19) -> PlayerLevel.BadgeId, result.obtained_badge_point (tag 69) -> BadgeExp +=.
/// </summary>
public class SaveVsmOnResultCommandHandler : IRequestHandler<SaveVsmOnResultCommand, Response>
{
    private readonly ILogger<SaveVsmOnResultCommandHandler> _logger;

    private readonly ServerDbContext _context;

    private readonly CardServerConfig _config;

    private readonly ServerInfinite.Lobbies.FriendPlayedReporter? _played;

    public SaveVsmOnResultCommandHandler(ILogger<SaveVsmOnResultCommandHandler> logger, ServerDbContext context, IOptions<CardServerConfig> options,
        ServerInfinite.Lobbies.FriendPlayedReporter? played = null)
    {
        _logger = logger;
        _context = context;
        _config = options.Value;
        _played = played;
    }

    public Task<Response> Handle(SaveVsmOnResultCommand request, CancellationToken cancellationToken)
    {
        Request.SaveVsmOnResult save = request.Request.save_vsm_on_result;
        if (_config.LogNetworkReport && save?.NetworkReport != null)
            _logger.LogInformation("{Line}", NetworkReportLine(save.PilotId, save.NetworkReport));
        if (save != null && save.Result != null && !string.IsNullOrEmpty(save.SessionId))
        {
            string sessionId = save.SessionId;
            long pilotId = save.PilotId;
            var cardProfile = _context.CardProfiles.FirstOrDefault(x => x.SessionId == sessionId && x.Id == ServerInfinite.Matchmaking.PilotId.ToLocalOrUnmatched(pilotId));
            if (cardProfile != null)
            {
                _logger.LogInformation("SaveVsmOnResult CardId={CardId} badge_id={BadgeId} badge_point={Point}", cardProfile.Id, save.Result.BadgeId, save.Result.ObtainedBadgePoint);
                // exp delta first, then the reported badge (a badge change may reset exp, see SaveBadgeCommand).
                SaveBadgeCommand badge = new SaveBadgeCommand(_context, _config, _logger);
                badge.Save(cardProfile, save.Result.ObtainedBadgePoint);
                badge.ApplyReportedBadge(cardProfile, save.Result.BadgeId, "SaveVsmOnResult");
                if (_config.OnlineMatching.PersistClassMatchResult)
                {
                    SaveClassMatchResult(cardProfile, save);
                }
                _context.SaveChanges();
                // exvs2-lobbies 2026-11-15: friends' last played (partner + foes; background, after this reply)
                _played?.Report(ServerInfinite.Matchmaking.PilotId.Wire(cardProfile.Id), save.Result.Partner, save.Result.Foes, "SaveVsmOnResult");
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

    /// <summary>
    /// exvs2-lobbies / EXPERIMENTAL (untested with the real game): Class Match G (OMM_CLASS) results.
    /// The cabinet computes the new rate/grade/class itself and uploads them; the server only stores them and
    /// returns them in the next PreLoadCard (rate_*, class_id_*, grade_*, class_*_win/lose).
    /// shuffle_flag = solo (shuffle) class record, otherwise the team record.
    /// </summary>
    private void SaveClassMatchResult(CardProfile cardProfile, Request.SaveVsmOnResult save)
    {
        var result = save.Result;
        if (result.OnlineMatchingMode != OnlineMatchingMode.OmmClass || result.class_match_result == null)
        {
            return;
        }
        var cmr = result.class_match_result;
        var solo = save.ShuffleFlag;
        BaseClassMatchRecord? record = solo
            ? _context.SoloClassMatchRecordDbSet.FirstOrDefault(x => x.CardProfile == cardProfile)
            : _context.TeamClassMatchRecordDbSet.FirstOrDefault(x => x.CardProfile == cardProfile);
        if (record == null)
        {
            _logger.LogWarning("SaveVsmOnResult class match: no {Kind} class record for card {CardId}", solo ? "solo" : "team", cardProfile.Id);
            return;
        }

        var newClass = solo ? cmr.ClassIdSolo : cmr.ClassIdTeam;
        var rate = cmr.AfterRate;
        if (!float.IsFinite(rate) || rate < 0f || rate > 100000f)
        {
            _logger.LogWarning("SaveVsmOnResult class match: ignoring implausible after_rate {Rate}", rate);
            rate = record.Rate;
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

        var winLoss = _context.WinLossRecordDbSet.FirstOrDefault(x => x.CardProfile == cardProfile);
        if (winLoss != null)
        {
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
            "SaveVsmOnResult class match card={CardId} {Kind} room={RoomId} win={Win} class={Class} grade={Grade} rate {Before}->{After} ({Obtained:+0.##;-0.##})",
            cardProfile.Id, solo ? "solo" : "team", result.RoomId, result.WinFlag, record.ClassId, cmr.GradeId,
            cmr.BeforeRate, record.Rate, cmr.ObtainedRate);
    }

    /// <summary>exvs2-lobbies: one log line per SaveVsmOnResult.network_report (no card data in it).</summary>
    public static string NetworkReportLine(uint pilotId, NetworkReport n) =>
        $"NETREPORT pilot={pilotId} input_delay={n.BattlePadInputDelayFrame}f start_delay={n.BattleStartDelayFrame}f " +
        $"delay_src={n.DelaySrcFlag} paused={n.TotalPosedNum}x/{n.TotalPosedFrame}f pcbs=[" +
        string.Join(" ", n.PcbDatas.Select(p =>
            $"{p.PcbSerial}@{p.LocId}:rtt={p.Rtt}ms,max={p.MaxRtt}ms,loss={p.PacketLostRate:0.###}")) + "]";
}
