using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Extensions;
using nue.protocol.exvs;
using ServerInfinite.Handlers.Game;
using ServerInfinite.Handlers.Game.Online;
using ServerInfinite.Handlers.Game.CustomRooms;
using ServerInfinite.Handlers.Game.Tournament;
using ServerInfinite.Persistence;
using Swan.Formatters;

namespace ServerInfinite.Controllers;

[ApiExplorerSettings(IgnoreApi = true)]
public class GameController : BaseController<GameController>
{
    private readonly IMediator mediator;
    private readonly ServerDbContext context;
    private readonly ServerInfinite.Models.Config.CardServerConfig config;
    private readonly IServiceScopeFactory scopeFactory;
    private readonly ServerInfinite.Lobbies.CardEventTracker? events;
    private readonly ServerInfinite.Moderation.ModerationGate? _moderation;
    private readonly ServerInfinite.CardEngine.CleanRoomCardServer? _cleanRoom;
    
    public GameController(IMediator mediator, ServerDbContext context,
        IOptions<ServerInfinite.Models.Config.CardServerConfig> options, IServiceScopeFactory scopeFactory,
        ServerInfinite.Lobbies.CardEventTracker? events = null,
        ServerInfinite.Moderation.ModerationGate? moderation = null,
        ServerInfinite.CardEngine.CleanRoomCardServer? cleanRoom = null)
    {
        _cleanRoom = cleanRoom is { Enabled: true } ? cleanRoom : null;
        this.events = events;
        this.mediator = mediator;
        this.context = context;
        this.config = options.Value;
        this.scopeFactory = scopeFactory;
        _moderation = moderation;
    }
    
    private static readonly ServerInfinite.Lobbies.ResultGapTrace ResultGap = new();

    [Route("")]
    [HttpPost]
    [RequestSizeLimit(4 * 1024 * 1024)]
    [Produces("application/protobuf")]
    public async Task<IActionResult> Game([FromBody] Request request)
    {
        // exvs2-lobbies: MaskCardSecretsInLog (default true) hides card codes in this upstream dump
        Logger.LogInformation("Request is {Request}",
            config.MaskCardSecretsInLog ? ServerInfinite.Lobbies.LogMask.Mask(request.Stringify()) : request.Stringify());

        var blocked = _moderation?.ForGame(request, ServerInfinite.Moderation.ModerationGate.Source(HttpContext), context);
        if (blocked is not null)
        {
            blocked.WriteHeaders(Response);
            Logger.LogInformation("moderation: refused a game call ({Code})", blocked.Error);
            return Ok(new Response
            {
                Type = request.Type,
                RequestId = request.RequestId,
                Error = Error.ErrUserLocked,
                ErrorMsg = blocked.Message,
            });
        }
        
        var baseAddress = Request.Host.ToString();

        // exvs2-lobbies: results-screen timing (logging only)
        if (config.LogResultGap)
            foreach (var line in ResultGap.Observe(request.Type, request.PcbSerial, Environment.TickCount64 / 1000.0))
                Logger.LogInformation("{Line}", line);

        // CardEngine.Mode = CleanRoom: our own card server answers (moderation above and the event log below still apply)
        if (_cleanRoom is not null)
        {
            var answer = await _cleanRoom.HandleAsync(request, HttpContext.Connection.RemoteIpAddress, baseAddress, HttpContext.RequestAborted);
            events?.Observe(request, answer);
            return Ok(answer);
        }

        // exvs2-lobbies results-hang draft: PostMatchWatchdogMs (default 0 = off). The handler runs in its own DI scope so
        // it can finish (and save) after the early reply.
        if (ServerInfinite.Lobbies.PostMatchWatchdog.Applies(config.PostMatchWatchdogMs, request.Type))
        {
            var started = DateTime.UtcNow;
            var (reply, timedOut) = await ServerInfinite.Lobbies.PostMatchWatchdog.RunAsync(request, config.PostMatchWatchdogMs,
                async () =>
                {
                    using var scope = scopeFactory.CreateScope();
                    var scoped = scope.ServiceProvider.GetRequiredService<IMediator>();
                    return await Dispatch(scoped, request, baseAddress);
                },
                late => Logger.LogWarning("WATCHDOG {Type} finished {Ms:0} ms after the request ({Outcome})", request.Type,
                    (DateTime.UtcNow - started).TotalMilliseconds,
                    late.IsCompletedSuccessfully ? "saved, " + late.Result.Error : "failed: " + late.Exception?.GetBaseException().Message));
            if (timedOut)
                Logger.LogWarning("WATCHDOG {Type} not finished after {Ms} ms: replied Success early (empty body)", request.Type,
                    ServerInfinite.Lobbies.PostMatchWatchdog.Clamp(config.PostMatchWatchdogMs));
            events?.Observe(request, reply);
            return Ok(reply);
        }

        var response = await Dispatch(mediator, request, baseAddress);
        // exvs2-lobbies 2026-11-17: structured events (logging only; the reply is not touched; enqueue only, no disk)
        events?.Observe(request, response);
        return Ok(response);
    }

    private async Task<Response> Dispatch(IMediator mediator, Request request, string baseAddress)
    {
        var response = request.Type switch
        {
            MethodType.MthdRegisterPcb => await mediator.Send(new RegisterPcbCommand(request, baseAddress)),
            MethodType.MthdRegisterPcbAck => await mediator.Send(new RegisterPcbAckCommand(request)),
            MethodType.MthdSaveInsideData => await mediator.Send(new SaveInsideDataCommand(request)),
            MethodType.MthdLoadGameData => await mediator.Send(new LoadGameDataQuery(request)),
            MethodType.MthdLoadRankMatch => await mediator.Send(new LoadRankMatchQuery(request)),
            MethodType.MthdLoadClassMatch => await mediator.Send(new LoadClassMatchCommand(request)),
            MethodType.MthdPreLoadCard => await mediator.Send(new PreLoadCardQuery(request)),
            MethodType.MthdLoadCard => await mediator.Send(new LoadCardQuery(request)),
            MethodType.MthdRegisterCard => await mediator.Send(new RegisterCardCommand(request)),
            MethodType.MthdSaveVsmResult => await mediator.Send(new SaveVsmResultCommand(request)),
            MethodType.MthdSaveVsmOnResult => await mediator.Send(new SaveVsmOnResultCommand(request)),
            MethodType.MthdSaveVscResult => await mediator.Send(new SaveVscResultCommand(request)),
            MethodType.MthdSaveVstResult => await mediator.Send(new SaveVstResultCommand(request)),
            MethodType.MthdSavePracticeResult => await mediator.Send(new SavePracticeResultCommand(request)),
            MethodType.MthdSaveStageResult => await mediator.Send(new SaveStageResultCommand(request)),
            MethodType.MthdSaveCharge => await mediator.Send(new SaveChargeCommand(request)),
                
            MethodType.MthdSaveBattleLog => await mediator.Send(new SaveBattleLogCommand(request)),
            MethodType.MthdSaveBattleLogOn => await mediator.Send(new SaveBattleLogOnCommand(request)),
            MethodType.MthdSaveUserPlayResearchData => await mediator.Send(new SaveUserPlayResearchDataCommand(request)),
            MethodType.MthdSaveResultCapture => await mediator.Send(new SaveResultCaptureCommand(request, baseAddress)),
            
            MethodType.MthdCheckCommunication => await mediator.Send(new CheckCommunicationQuery(request)),
            
            MethodType.MthdLoadSpotInfo => await mediator.Send(new LoadSpotInfoCommand(request)),
            MethodType.MthdLoadRanking => await mediator.Send(new LoadRankingQuery(request)),
            MethodType.MthdCheckTelop => await mediator.Send(new CheckTelopQuery(request)),
            MethodType.MthdLoadTelop => await mediator.Send(new LoadTelopQuery(request)),
            MethodType.MthdCheckMovieRelease => await mediator.Send(new CheckMovieReleaseQuery(request)),
            MethodType.MthdLoadSpotUrl => await mediator.Send(new LoadSpotUrlQuery(request)),
            // MethodType.MthdLoadReplayCard => await mediator.Send(new LoadReplayCardCommand(request, baseAddress)),
            // MethodType.MthdPreSaveReplay => await mediator.Send(new PreSaveReplayCommand(request, baseAddress)),
            MethodType.MthdLoadMeetingCard => await mediator.Send(new LoadMeetingCardCommand(request)),
            MethodType.MthdSaveTournamentResult => await mediator.Send(new SaveTournamentResultCommand(request)),
            MethodType.MthdLoadBlackList => await mediator.Send(new LoadBlackListQuery(request)),
            MethodType.MthdStartTournament => await mediator.Send(new StartTournamentCommand(request)),
            MethodType.MthdPing => await mediator.Send(new PingCommand(request)),
            MethodType.MthdCheckTime => await mediator.Send(new CheckTimeQuery(request)),
            MethodType.MthdSaveLog => await mediator.Send(new SaveLogCommand(request)),
            MethodType.MthdCheckResourceData => await mediator.Send(new CheckResourceDataQuery(request)),
            // exvs2-lobbies 2026-11-15: results-screen friend request / NG (306), forwarded to the matchmaker
            MethodType.MthdRegisterOption when config.Friends.Enabled => await mediator.Send(new RegisterOptionCommand(request)),
            // exvs2-lobbies 2026-11-17: LM Custom Match room search (418) / room pick (419)
            MethodType.MthdLoadRoom when config.CustomRooms.Enabled => await mediator.Send(new LoadRoomQuery(request)),
            MethodType.MthdRegisterRoom when config.CustomRooms.Enabled => await mediator.Send(new RegisterRoomCommand(request)),
            // exvs2-lobbies results-hang fix #4: store-nothing answers for 205/211/225/306/406/407 (off by default)
            var t when config.PostMatchStubs && PostMatchStubCommandHandler.Methods.Contains(t)
                => await mediator.Send(new PostMatchStubCommand(request)),
            _ => UnhandledResponse(request)
        };

        return response;
    }
    
    private Response UnhandledResponse(Request request)
    {
        Logger.LogWarning("Unhandled case: {Type}", request.Type);
        return new Response
        {
            Type = request.Type,
            RequestId = request.RequestId,
            Error = Error.ErrServer,
            ErrorMsg = "Unhandled case"
        };
    }
}