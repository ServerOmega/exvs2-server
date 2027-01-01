using MediatR;
using Microsoft.EntityFrameworkCore;
using nue.protocol.exvs;
using ServerInfinite.Commands.PreLoadCard;
using ServerInfinite.Commands.PreLoadCard.LoadPlayer;
using ServerInfinite.Commands.PreLoadCard.MobileUserGroup;
using ServerInfinite.Models.Cards;
using ServerInfinite.Persistence;

namespace ServerInfinite.Handlers.Game;

public record PreLoadCardQuery(Request Request) : IRequest<Response>;

public class PreLoadCardQueryHandler : IRequestHandler<PreLoadCardQuery, Response>
{
    private readonly ILogger<PreLoadCardQueryHandler> _logger;
    private readonly ServerDbContext _context;
    private readonly ServerInfinite.Matchmaking.ICustomRoomClient? _rooms;
    private readonly ServerInfinite.Models.Config.CustomRoomConfigurations _roomCfg;
    private readonly CardPlayBind? _play;
    private readonly Microsoft.AspNetCore.Http.IHttpContextAccessor? _http;
    private static readonly ServerInfinite.Lobbies.IpRateLimiter NewCards = new(30, 10);

    public PreLoadCardQueryHandler(ILogger<PreLoadCardQueryHandler> logger, ServerDbContext context,
        Microsoft.Extensions.Options.IOptions<ServerInfinite.Models.Config.CardServerConfig>? options = null,
        ServerInfinite.Matchmaking.ICustomRoomClient? rooms = null, CardPlayBind? play = null,
        Microsoft.AspNetCore.Http.IHttpContextAccessor? http = null)
    {
        _logger = logger;
        _context = context;
        _rooms = rooms;
        _roomCfg = options?.Value.CustomRooms ?? new ServerInfinite.Models.Config.CustomRoomConfigurations();
        _play = play;
        _http = http;
    }

    public async Task<Response> Handle(PreLoadCardQuery query, CancellationToken cancellationToken)
    {
        var request = query.Request;
        var response = new Response
        {
            Type = request.Type,
            RequestId = request.RequestId,
            Error = Error.Success
        };

        var preLoadCardRequest = request.pre_load_card;
        if (preLoadCardRequest is null || !CardIdentity.Ok(preLoadCardRequest.AccessCode) || !CardIdentity.Ok(preLoadCardRequest.ChipId))
        {
            response.Error = Error.ErrServer;
            return response;
        }
        
        var cardProfile = await _context.CardProfiles
            .FirstOrDefaultAsync(x => x.AccessCode == preLoadCardRequest.AccessCode && x.ChipId == preLoadCardRequest.ChipId, cancellationToken);
        
        var sessionId = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

        if (cardProfile != null)
        {
            return await ReadAndReturn(request, preLoadCardRequest, cardProfile, sessionId, response);
        }
        
        var src = _http?.HttpContext?.Connection.RemoteIpAddress?.ToString() ?? request.PcbSerial ?? "?";
        var now = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        if (!NewCards.TryAcquire(src, now))
        {
            _logger.LogInformation("PreLoadCard: new-card rate limit");
            response.Error = Error.ErrServer;
            return response;
        }

        _logger.LogInformation("Card not exist for ChipId = {ChipId}, Now creating...", preLoadCardRequest.ChipId);

        var newCardProfile = new CardProfile()
        {
            AccessCode = preLoadCardRequest.AccessCode,
            ChipId = preLoadCardRequest.ChipId,
            SessionId = sessionId,
            UserName = "EXVS2-" + GetRandomAlphaNumeric(6),
            IsNewCard = true,
            DistinctTeamFormationToken = Guid.NewGuid().ToString("n").Substring(0, 16),
            LastPlayedAt = (ulong)DateTimeOffset.Now.ToUnixTimeSeconds()
        };

        // Provenance for shared-friends auto-approval: this server allocated the Friend ID. Only with a card server id
        // (unprefixed ids can't be told apart from another server's), never on any other path that creates a row.
        if (ServerInfinite.Matchmaking.PilotId.ServerId > 0)
        {
            newCardProfile.FriendIdIssuedUtc = DateTime.UtcNow;
            newCardProfile.FriendIdIssuedServerId = ServerInfinite.Matchmaking.PilotId.ServerId;
        }

        // Tracker slots default to None (0); player configures them in WebUI / game.
        newCardProfile.DefaultStickerProfile.Tracker1 = 0;
        newCardProfile.DefaultStickerProfile.Tracker2 = 0;
        newCardProfile.DefaultStickerProfile.Tracker3 = 0;
        
        _context.CardProfiles.Add(newCardProfile);
        await _context.SaveChangesAsync(cancellationToken);
        _play?.Note(request.PcbSerial, newCardProfile);
        
        response.pre_load_card = new Response.PreLoadCard
        {
            SessionId = sessionId,
            AcidResponse = null,
            AcidError = AcidError.AcidSuccess,
            IsNewCard = true
        };
        
        return response;
    }

    private async Task<Response> ReadAndReturn(Request request, Request.PreLoadCard preLoadCardRequest, CardProfile cardProfile,
        string sessionId, Response response)
    {
        if (cardProfile.OperatorLocked)
        {
            _logger.LogInformation("Operator card: locked card refused, pilot {PilotId}", cardProfile.Id);
            response.Error = Error.ErrServer;
            return response;
        }

        _logger.LogInformation("Card exists for ChipId = {ChipId}, Now reading from Database",
            preLoadCardRequest.ChipId);
        
        cardProfile.SessionId = sessionId;
        await _context.SaveChangesAsync();
        _play?.Note(request.PcbSerial, cardProfile);
        
        if (cardProfile.IsNewCard)
        {
            _logger.LogInformation("ChipId = {} is still a new card, will go to RegisterCard", preLoadCardRequest.ChipId);
            response.pre_load_card = new Response.PreLoadCard
            {
                SessionId = sessionId,
                AcidResponse = null,
                AcidError = AcidError.AcidSuccess,
                IsNewCard = true
            };
            return response;
        }
        
        var gamepadSetting = await _context.GamepadSettingDbSet
            .FirstAsync(x => x.CardProfile == cardProfile);

        var playerLevel = await _context.PlayerLevelDbSet
            .FirstAsync(x => x.CardProfile == cardProfile);

        var mobileUserGroup = new Response.PreLoadCard.MobileUserGroup()
        {
            BadgeId = playerLevel.BadgeId,
            BadgeExp = playerLevel.BadgeExp,
            AuthFlag = true,
            GamePadStyle = gamepadSetting.GamePadStyle,
            customize_group = new Response.PreLoadCard.MobileUserGroup.CustomizeGroup()
            {
                NaviBoostRemains = 9999,
                GuestNavAnnivFlag = false,
                // `quick_start_flag` (tag 13) filled by QuickStartFlagCommand from persisted data.
                QuickStartFlag = false,
                // Client `command_disp_config` (CustomizeGroup tag 14). Command Display enum.
                CommandDispConfig = gamepadSetting.CommandDispConfig,
                // Server-only legacy fields (tags 51, 52) retained until WebUI is migrated.
                GpBoostRemains = 9999,
                TagSkillPointBoostFlag = true,
            }
        };
        
        var mobileUserGroupCommands = new List<IPreLoadMobileUserGroupCommand>()
        {
            new PreLoadMobileUserBasicInformationCommand(_context),
            new DisplaySettingCommand(_context),
            new PreLoadTitleCommand(_context),
            new PreLoadTriadPartnerCommand(_context),
            new NaviSettingCommand(_context),
            new BoostSettingCommand(_context),
            new NaviCommand(_context),
            new MobileSuitCommand(_context),
            new ChallengeMissionCommand(_context),
            new QuickStartFlagCommand(_context)
        };
        
        mobileUserGroupCommands.ForEach(command => command.Fill(cardProfile, mobileUserGroup));

        // LoadPlayer tags 40-43 were rebuilt to match the new client schema
        // (rate_solo / rate_team / grade_1_solo / grade_1_team). The two grade flags
        // are required, so seed safe defaults; the per-class fillers below still
        // populate rate_solo / rate_team.
        var loadPlayer = new Response.PreLoadCard.LoadPlayer
        {
            Grade1Solo = false,
            Grade1Team = false
        };

        var preLoadPlayerCommands = new List<IPreLoadPlayerCommand>()
        {
            new PreLoadPlayerBasicInformationCommand(_context),
            new PlayerLevelCommand(_context),
            new SoloClassInformationCommand(_context),
            new TeamClassInformationCommand(_context),
            new WinLossDataCommand(_context)
        };
        
        preLoadPlayerCommands.ForEach(command => command.Fill(cardProfile, loadPlayer));
        
        response.pre_load_card = new Response.PreLoadCard
        {
            SessionId = sessionId,
            AcidResponse = null,
            AcidError = AcidError.AcidSuccess,
            AmId = ServerInfinite.Matchmaking.PilotId.Wire(cardProfile.Id),
            IsNewCard = false,
            User = mobileUserGroup,
            load_player = loadPlayer
        };
        
        var preLoadCardCommands = new List<IPreLoadCardCommand>()
        {
            new PrivateRoomCommand(_context)
        };
        
        preLoadCardCommands.ForEach(command => command.Fill(cardProfile, response.pre_load_card));

        // exvs2-lobbies 2026-11-17 (EXPERIMENTAL, CustomRooms.SendMatchingTag): Custom Match room picked on the LM today
        if (_roomCfg.Enabled && _roomCfg.SendMatchingTag && _rooms != null && response.pre_load_card.matching_tag == null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var room = await _rooms.SelectedForAsync(response.pre_load_card.AmId, cts.Token);
                if (room != null)
                {
                    response.pre_load_card.matching_tag = ServerInfinite.Matchmaking.CustomRoomReplies.MatchingTag(room,
                        _roomCfg.SoloWorldId, _roomCfg.TeamWorldId);
                    _logger.LogInformation("ROOM-TAG pilot={Pilot} room={Room} world={World} matching={Matching}",
                        response.pre_load_card.AmId, room.RoomId, response.pre_load_card.matching_tag.WorldId, room.MatchingType);
                }
            }
            catch (Exception e)
            {
                _logger.LogWarning("ROOM-TAG skipped: room registry unavailable ({Error})", e.GetBaseException().Message);
            }
        }
        
        return response;
    }

    string GetRandomAlphaNumeric(int length)
    {
        var chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        var random = new Random();
        var list = Enumerable.Repeat(0, length).Select(x=>chars[random.Next(chars.Length)]);
        return string.Join("", list);
    }
}
