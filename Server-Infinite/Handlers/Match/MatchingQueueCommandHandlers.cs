using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using nue.protocol.mms;
using ServerInfinite.Lobbies;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Handlers.Match;

// exvs2-lobbies / EXPERIMENTAL: EntryMatching / CheckMatching / CancelMatching (upstream answered ERR_SERVER).
// Shapes follow static analysis of vsac29 (analysis/matchmaking.md 2.2-2.4); never tested with the real game.

public record EntryMatchingCommand(Request Request) : IRequest<Response>;
public record CheckMatchingCommand(Request Request) : IRequest<Response>;
public record CancelMatchingCommand(Request Request) : IRequest<Response>;

internal static class MmsClock
{
    // Monotonic seconds: matchmaking only uses differences, and a wall-clock step (NTP, VM resume) must not
    // expire or extend every waiting cabinet at once (seen in the 2026-11-13 load test on the box).
    /// <summary>The HTTP source IP (IPv4-mapped addresses unmapped). No proxy headers are trusted.</summary>
    public static string? Source(IHttpContextAccessor? http)
    {
        var src = http?.HttpContext?.Connection.RemoteIpAddress;
        if (src is { IsIPv4MappedToIPv6: true }) src = src.MapToIPv4();
        return src?.ToString();
    }

    public static double Now => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
}

public class EntryMatchingCommandHandler : IRequestHandler<EntryMatchingCommand, Response>
{
    private readonly Matchmaker _mm;
    private readonly OnlineMatchingConfigurations _cfg;
    private readonly IHttpContextAccessor? _http;
    private readonly ServerInfinite.Moderation.ModerationGate? _moderation;
    private readonly ILogger<EntryMatchingCommandHandler>? _log;

    public EntryMatchingCommandHandler(Matchmaker mm, IOptions<CardServerConfig> options, IHttpContextAccessor? http = null,
        ServerInfinite.Moderation.ModerationGate? moderation = null, ILogger<EntryMatchingCommandHandler>? log = null)
    {
        _mm = mm;
        _cfg = options.Value.OnlineMatching;
        _http = http;
        _moderation = moderation;
        _log = log;
    }

    public Task<Response> Handle(EntryMatchingCommand request, CancellationToken cancellationToken)
    {
        var req = request.Request;
        var e = req.entry_matching;
        var response = new Response { Type = req.Type, RequestId = req.RequestId ?? "" };
        if (e?.Myclient == null)
        {
            response.Code = ErrorCode.ErrRequest;
            return Task.FromResult(response);
        }
        // request source IP for the address diagnostics (no proxy headers are trusted)
        var src = _http?.HttpContext?.Connection.RemoteIpAddress;
        if (src is { IsIPv4MappedToIPv6: true }) src = src.MapToIPv4();
        var amIds = e.Groups.Select(g => g.Player?.BanapassportAmId ?? 0)
            .Append(e.Myplayer?.BanapassportAmId ?? 0);
        var blocked = _moderation?.ForMatch(src?.ToString(), e.Myclient.GlobalIpaddress, amIds);
        if (blocked is not null && _http?.HttpContext is { } http)
        {
            blocked.WriteHeaders(http.Response);
            var am = e.Groups.Select(g => g.Player?.BanapassportAmId ?? 0).Concat(new[] { e.Myplayer?.BanapassportAmId ?? 0 })
                .Where(id => id > 0).Distinct().Take(8);
            _log?.LogInformation("moderation: refused a queue entry ({Code}) am={Am} src={Src}",
                blocked.Error, string.Join(",", am), NetworkAccess.MaskIp(src?.ToString()));
            response.Code = ErrorCode.ErrMaintenance;
            response.entry_matching = new Response.EntryMatching { PolingInterval = Math.Max(1u, _cfg.PollingIntervalSeconds), ApplyId = e.ApplyId };
            return Task.FromResult(response);
        }
        response.Code = _mm.Entry(e, MmsClock.Now, src?.ToString());
        // The game only reads poling_interval (seconds); apply_id is proto2-required so echo it.
        response.entry_matching = new Response.EntryMatching
        {
            PolingInterval = Math.Max(1u, _cfg.PollingIntervalSeconds),
            ApplyId = e.ApplyId
        };
        return Task.FromResult(response);
    }
}

public class CheckMatchingCommandHandler : IRequestHandler<CheckMatchingCommand, Response>
{
    private readonly Matchmaker _mm;
    private readonly IHttpContextAccessor? _http;
    private readonly ServerInfinite.Moderation.ModerationGate? _moderation;
    private readonly ILogger<CheckMatchingCommandHandler>? _log;

    public CheckMatchingCommandHandler(Matchmaker mm, IHttpContextAccessor? http = null,
        ServerInfinite.Moderation.ModerationGate? moderation = null, ILogger<CheckMatchingCommandHandler>? log = null)
    {
        _mm = mm;
        _http = http;
        _moderation = moderation;
        _log = log;
    }

    public Task<Response> Handle(CheckMatchingCommand request, CancellationToken cancellationToken)
    {
        var req = request.Request;
        var blocked = _moderation?.ForMatch(MmsClock.Source(_http), null, _mm.AmIdsFor(req.check_matching?.NodeId ?? 0));
        if (blocked is not null && _http?.HttpContext is { } http)
        {
            blocked.WriteHeaders(http.Response);
            var node = req.check_matching?.NodeId ?? 0;
            var am = _mm.AmIdsFor(node).Where(id => id > 0).Distinct().Take(8);
            _log?.LogInformation("moderation: refused a queue check ({Code}) am={Am} src={Src}",
                blocked.Error, string.Join(",", am), NetworkAccess.MaskIp(MmsClock.Source(_http)));
            // Drop the search so other cabinets cannot be matched with a banned card or address.
            _mm.DropBanned(node, MmsClock.Now);
            return Task.FromResult(new Response { Type = req.Type, RequestId = req.RequestId ?? "", Code = ErrorCode.ErrMaintenance, check_matching = new Response.CheckMatching() });
        }
        var (code, room, applyId) = _mm.Check(req.check_matching?.NodeId ?? 0, MmsClock.Now, MmsClock.Source(_http));
        var body = new Response.CheckMatching();
        if (room != null)
        {
            // room_id + ALL clients incl. the requester and CPU stand-ins; group_id = team (0/1)
            body.RoomId = room.RoomId;
            body.ApplyId = applyId;
            // SamePublicIpUseLan (default off): same-public-IP members get their LAN address as global
            body.Clients.AddRange(_mm.ClientsFor(room, req.check_matching?.NodeId ?? 0).Select(c => new Response.CheckMatching.MatchedClient
            {
                GroupId = c.Group,
                Client = c.Client
            }));
        }
        else if (code == ErrorCode.Success)
        {
            var nodeId = req.check_matching?.NodeId ?? 0;
            var now = MmsClock.Now;
            // TeamUpWaitPracticeCpuBattle (default off): 2 humans + 2 CPU stand-ins, practice room_id
            // + apply_id. The matchmaker did not commit a Room, so a later 4-human room can still form.
            var battle = _mm.PracticeCpuBattleFor(nodeId, now);
            if (battle != null)
            {
                body.RoomId = battle.Value.RoomId;
                body.ApplyId = battle.Value.ApplyId;
                body.Clients.AddRange(battle.Value.Clients.Select(c => new Response.CheckMatching.MatchedClient
                {
                    GroupId = c.Group,
                    Client = c.Client
                }));
            }
            else
            {
                // TeamUpWaitPracticeRoster (default off, known harmful): 2-client list, no room_id.
                var practice = _mm.PracticeRosterFor(nodeId, now);
                if (practice != null)
                {
                    body.Clients.AddRange(practice.Select(c => new Response.CheckMatching.MatchedClient
                    {
                        GroupId = c.Group,
                        Client = c.Client
                    }));
                }
            }
        }
        // code 0 + empty client list = "keep polling"; a practice CPU battle has a practice room_id
        // but no committed Room on the matchmaker
        return Task.FromResult(new Response
        {
            Type = req.Type,
            RequestId = req.RequestId ?? "",
            Code = code,
            check_matching = body
        });
    }
}

public class CancelMatchingCommandHandler : IRequestHandler<CancelMatchingCommand, Response>
{
    private readonly Matchmaker _mm;
    private readonly IHttpContextAccessor? _http;

    public CancelMatchingCommandHandler(Matchmaker mm, IHttpContextAccessor? http = null)
    {
        _mm = mm;
        _http = http;
    }

    public Task<Response> Handle(CancelMatchingCommand request, CancellationToken cancellationToken)
    {
        var req = request.Request;
        _mm.Cancel(req.cancel_matching?.NodeId ?? 0, MmsClock.Now, req.cancel_matching?.ApplyId ?? 0, MmsClock.Source(_http));   // the game ignores this reply
        return Task.FromResult(new Response
        {
            Type = req.Type,
            RequestId = req.RequestId ?? "",
            Code = ErrorCode.Success,
            cancel_matching = new Response.CancelMatching()
        });
    }
}
