using MediatR;
using Microsoft.Extensions.Options;
using nue.protocol.exvs;
using ServerInfinite.Lobbies;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.Persistence;

namespace ServerInfinite.Handlers.Game;

/// <summary>
/// [exvs2-lobbies 2026-11-15] RegisterOption (306): results-screen friend request (フレンド申請) and NG (block).
/// The game gets the empty success reply at once (it only needs Error = Success); the request is then forwarded to
/// the shared matchmaker in the background (Lobbies/RegisterOptionLogic) and queued in the friends outbox if the
/// matchmaker cannot take it. Used whenever Friends.Enabled is true (independent of PostMatchStubs).
/// </summary>
public record RegisterOptionCommand(Request Request) : IRequest<Response>;

public class RegisterOptionCommandHandler : IRequestHandler<RegisterOptionCommand, Response>
{
    private readonly ILogger<RegisterOptionCommandHandler> _logger;
    private readonly ServerDbContext _context;
    private readonly IFriendClient _friends;
    private readonly FriendOutbox _outbox;
    private readonly CardPlayBind? _play;

    public RegisterOptionCommandHandler(ILogger<RegisterOptionCommandHandler> logger, ServerDbContext context,
        IFriendClient friends, FriendOutbox outbox, CardPlayBind? play = null)
    {
        _logger = logger;
        _context = context;
        _friends = friends;
        _outbox = outbox;
        _play = play;
    }

    public Task<Response> Handle(RegisterOptionCommand command, CancellationToken cancellationToken)
    {
        var q = command.Request;
        var r = new Response { Type = q.Type, RequestId = q.RequestId, Error = Error.Success, register_option = new Response.RegisterOption() };
        var o = q.register_option;
        if (o == null)
        {
            _logger.LogWarning("RegisterOption without a body: answered success, nothing stored");
            return Task.FromResult(r);
        }
        var user = o.MobileUserId;
        var friend = o.FriendPilotId;
        var ng = o.NgPilotId;
        if (_play is not null && !_play.PcbHolds(q.PcbSerial, user))
        {
            _logger.LogInformation("RegisterOption: refused a pilot that this cabinet did not load");
            r.Error = Error.ErrServer;
            return Task.FromResult(r);
        }
        _logger.LogInformation("RegisterOption user={User} friend={Friend} ng={Ng}", user, friend, ng);
        if (friend == 0 && ng == 0) return Task.FromResult(r);

        // Look the sender up now (the DbContext is request-scoped); forward after replying.
        var local = PilotId.ToLocalOrUnmatched(user);
        var name = local > 0
            ? _context.CardProfiles.Where(x => x.Id == local).Select(x => x.UserName ?? "").FirstOrDefault()
            : null;
        var log = _logger;
        var client = _friends;
        var outbox = _outbox;
        _ = Task.Run(async () =>
        {
            try
            {
                await RegisterOptionLogic.HandleAsync(user, friend, ng, id => id == local ? name : null, client, outbox,
                    m => log.LogInformation("{Message}", m));
            }
            catch (Exception ex)
            {
                log.LogWarning("RegisterOption forwarding failed: {Error}", ex.Message);
            }
        });
        return Task.FromResult(r);
    }
}
