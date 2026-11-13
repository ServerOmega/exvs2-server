using MediatR;
using Microsoft.Extensions.Options;
using ServerInfinite.Models.Config;
using nue.protocol.exvs;
using ServerInfinite.Commands.ClassMatch;
using ServerInfinite.Commands.ClassMatch.SoloThreshold;
using ServerInfinite.Commands.ClassMatch.TeamThreshold;
using ServerInfinite.Persistence;

namespace ServerInfinite.Handlers.Game;

public record LoadClassMatchCommand(Request Request) : IRequest<Response>;

public class LoadClassMatchCommandHandler : IRequestHandler<LoadClassMatchCommand, Response>
{
    private readonly ILogger<LoadClassMatchCommandHandler> _logger;
    private readonly ServerDbContext _context;
    private readonly OnlineMatchingConfigurations _online;

    public LoadClassMatchCommandHandler(ILogger<LoadClassMatchCommandHandler> logger, ServerDbContext context,
        IOptions<CardServerConfig> options)
    {
        _logger = logger;
        _context = context;
        _online = options.Value.OnlineMatching;
    }
    
    public Task<Response> Handle(LoadClassMatchCommand command, CancellationToken cancellationToken)
    {
        var request = command.Request;

        // Approximately:
        // Rate obtained in Win = ConstantRate * [1 + (WinScore / WinScoreCoefficient)],
        // but if you win the one which has significantly lower Rate, the Win Point will be lesser
        // Rate deducted in Loss = ConstantRate, but if you loss to the one which has Higher Rate, the Loss Point will be lesser
        var loadClassMatchResponse = new Response.LoadClassMatch()
        {
            // Revision 141 requires this submessage even without online matchmaking.
            search_ratios = new Response.LoadClassMatch.SearchRatioTable(),
            ConstantRate = 10, // Mainly relies on this Rate for both Win and Loss
            WinScoreCoefficient = 25000, // During Class Match Pt calculation, Player Battle Score will be divided by this factor
            ClassBaseWinPoint = 50,
            ClassBaseLosePoint = 10,
            ClassWinResultBonus = 1,
            ClassLoseResultBonus = 0,
            ClassWinBonus = 1,
            SearchRatio1 = 1,
            SearchRatio2 = 2,
            SearchRatio3 = 3,
            NextClassUpdateDate = GetNextMonday(DateTime.Today).ToString("yyyy.%M.dd"),
            OverStartDate = (ulong)(DateTimeOffset.Now - TimeSpan.FromDays(10)).ToUnixTimeSeconds()
        };
        
        // exvs2-lobbies: schedule / pattern / request tables that drive the ranked (Class Match G) search.
        FillClassMatchingTables(loadClassMatchResponse);

        var loadClassMatchCommands = new List<IClassMatchFillerCommand>()
        {
            // For 1. Showing current User percentile in Main Screen, and 2. Showing progress bar after battle
            new SoloPilotThresholdFiller(_context),
            new SoloValiantThresholdFiller(_context),
            new SoloAceThresholdFiller(_context),
            new SoloOverThresholdFiller(_context),
            new TeamPilotThresholdFiller(_context),
            new TeamValiantThresholdFiller(_context),
            new TeamAceThresholdFiller(_context),
            new TeamOverThresholdFiller(_context),
            // For Showing Upgrade % and Downgrade % in Main Screen
            new PilotClassChangePercentageCommand(),
            new ValiantClassChangePercentageCommand(),
            new AceClassChangePercentageCommand(),
            new OverClassChangePercentageCommand()
        };
        
        loadClassMatchCommands.ForEach(loadClassMatchCommand => loadClassMatchCommand.Fill(loadClassMatchResponse));
        
        var response = new Response
        {
            Type = request.Type,
            RequestId = request.RequestId,
            Error = Error.Success,
            load_class_match = loadClassMatchResponse
        };

        
        return Task.FromResult(response);
    }
    
    /// <summary>
    /// exvs2-lobbies / EXPERIMENTAL. The cabinet picks a schedule row covering "now", takes its pattern and looks up
    /// (class, grade) -> level_id; level is sent to the MMS as attr4 (default 3 if nothing matches). IB seems to
    /// compare against the local hour (0..27, arcade day) rather than unix time [static analysis], so by default
    /// both an hour row and a unix row are sent, pointing at the same pattern.
    /// Grade buckets: grades 10-8 -> level 1, 7-5 -> 2, 4-3 -> 3, 2-1 -> 4 (0 = unknown -> level 3).
    /// </summary>
    private void FillClassMatchingTables(Response.LoadClassMatch response)
    {
        const uint patternId = 1;
        var mode = (_online.ClassMatchScheduleMode ?? "Both").Trim().ToLowerInvariant();
        if (mode is "both" or "hours")
        {
            response.ClassMatchingTimeSchedules.Add(new Response.LoadClassMatch.ClassMatchingTimeSchedule
            {
                StartAt = 0, EndAt = 27, PatternId = patternId
            });
        }
        if (mode is "both" or "unixtime" || response.ClassMatchingTimeSchedules.Count == 0)
        {
            response.ClassMatchingTimeSchedules.Add(new Response.LoadClassMatch.ClassMatchingTimeSchedule
            {
                StartAt = (ulong)(DateTimeOffset.Now - TimeSpan.FromDays(10)).ToUnixTimeSeconds(),
                EndAt = (ulong)(DateTimeOffset.Now + TimeSpan.FromDays(365)).ToUnixTimeSeconds(),
                PatternId = patternId
            });
        }

        var gradeBuckets = new (uint Level, uint Start, uint End)[] { (1, 8, 10), (2, 5, 7), (3, 3, 4), (4, 1, 2), (3, 0, 0) };
        var pattern = new Response.LoadClassMatch.ClassMatchingPatternTable { PatternId = patternId };
        for (uint classId = 1; classId <= 4; classId++)
        {
            foreach (var (level, start, end) in gradeBuckets)
            {
                var row = new Response.LoadClassMatch.ClassMatchingPatternTable.ClassMatchingPattern
                {
                    ClassId = classId, LevelId = level, GradeIdStart = start, GradeIdEnd = end
                };
                pattern.ClassMatchingSoloes.Add(row);
                if (classId >= 2) // Pilot (1) is solo-only per the official rules
                {
                    pattern.ClassMatchingTeams.Add(new Response.LoadClassMatch.ClassMatchingPatternTable.ClassMatchingPattern
                    {
                        ClassId = classId, LevelId = level, GradeIdStart = start, GradeIdEnd = end
                    });
                }
            }
        }
        response.ClassMatchingPatternTables.Add(pattern);

        // One room search id for everything: with a single central matcher "make room vs search" does not matter.
        response.ClassMatchingRequestTables.Add(new Response.LoadClassMatch.ClassMatchingRequest
        {
            MakeRoomFlag = true,
            MatchingTryNum = 3,
            RoomSearchId = 1,
            SeqNum = 1
        });

        response.search_ratios ??= new Response.LoadClassMatch.SearchRatioTable();
        for (uint classId = 1; classId <= 4; classId++)
        {
            for (uint level = 1; level <= 4; level++)
            {
                response.search_ratios.search_ratio_solo.Add(new Response.LoadClassMatch.SearchRatioTable.SearchRatio
                {
                    ClassId = classId, LevelId = level, Num = 1, search_ratio = 1
                });
                if (classId >= 2)
                {
                    response.search_ratios.search_ratio_team.Add(new Response.LoadClassMatch.SearchRatioTable.SearchRatio
                    {
                        ClassId = classId, LevelId = level, Num = 1, search_ratio = 1
                    });
                }
            }
        }
    }

    DateTime GetNextMonday(DateTime start)
    {
        int daysToAdd = ((int) DayOfWeek.Monday - (int) start.DayOfWeek + 7) % 7;
        return start.AddDays(daysToAdd);
    }
}
