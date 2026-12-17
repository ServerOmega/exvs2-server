using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Controllers.UI;

/// <summary>
/// Read-only operator pages: who is online, today's rooms, federation peers, and recent events.
/// Same rule as the other operator routes: loopback, or an operator password session. Nothing here changes a ban,
/// a setting, or Relay.ForwardData.
/// </summary>
[ApiController]
[Route("ui/operator")]
public class OperatorConsoleController : ControllerBase
{
    private readonly OperatorAccess _access;
    private readonly PlayerListStatus _players;
    private readonly IOptions<CardServerConfig> _cfg;
    private readonly CustomRoomStore? _rooms;
    private readonly FederationNode? _federation;

    private readonly Matchmaker? _matchmaker;

    public OperatorConsoleController(OperatorAccess access, PlayerListStatus players, IOptions<CardServerConfig> cfg,
        CustomRoomStore? rooms = null, FederationNode? federation = null, Matchmaker? matchmaker = null)
    {
        _access = access;
        _players = players;
        _cfg = cfg;
        _rooms = rooms;
        _federation = federation;
        _matchmaker = matchmaker;
    }

    private OperatorPrincipal? Me => _access.Resolve(HttpContext);
    private bool Can(string perm) => Me?.Can(perm) == true;
    private bool SeesIps => Can(OperatorPermissions.PlayerIps);

    private ObjectResult Denied() => StatusCode(403, new OperatorSaveResponse
    {
        Status = "NotOperator",
        Messages = { _access.PasswordSet ? "Sign in with the operator password." : "Open this page on the PC running the server (http://localhost)." },
    });

    /// <summary>Every player currently online: name, pilot id, server, and status.</summary>
    [HttpGet("online")]
    public ActionResult<OnlinePlayersResponse> Online()
    {
        if (!Can(OperatorPermissions.Players) && !Can(OperatorPermissions.Dashboard) && !Can(OperatorPermissions.Moderation)) return Denied();
        Response.Headers.CacheControl = "no-store";
        var reply = _players.Get();
        var name = _cfg.Value.ServerName;
        var addresses = _matchmaker is null
            ? null
            : OnlinePlayerList.AddressesFor(_matchmaker.CopyOperatorAddresses(), _matchmaker.Relay?.CopyV6());
        return new OnlinePlayersResponse
        {
            ServerName = string.IsNullOrWhiteSpace(name) ? "This server" : name.Trim(),
            Online = reply.Online,
            Searching = reply.Searching,
            InMatch = reply.InMatch,
            Matches = reply.Matches,
            Players = OnlinePlayerList.From(reply, name, SeesIps ? addresses : null),
        };
    }

    /// <summary>Today's custom rooms. Room codes are not included.</summary>
    [HttpGet("rooms")]
    public ActionResult<OperatorRoomsResponse> Rooms()
    {
        if (!Can(OperatorPermissions.Dashboard) && !Can(OperatorPermissions.Players)) return Denied();
        Response.Headers.CacheControl = "no-store";
        var server = string.IsNullOrWhiteSpace(_cfg.Value.ServerName) ? "This server" : _cfg.Value.ServerName.Trim();
        var rooms = _rooms?.ForOperator() ?? Array.Empty<OperatorRoomInfo>();
        return new OperatorRoomsResponse
        {
            Rooms = rooms.Select(r => new OperatorRoomDto
            {
                RoomId = r.RoomId,
                Name = string.IsNullOrWhiteSpace(r.Name) ? "Unnamed room" : r.Name,
                Kind = r.Kind,
                Mode = r.Mode,
                Place = string.IsNullOrWhiteSpace(r.Place) ? server : r.Place,
                Members = r.Members,
                Open = r.Open,
                People = r.People.Select(p => new OperatorRoomPersonDto { PilotId = p.PilotId, Name = p.Name }).ToList(),
            }).ToList(),
        };
    }

    /// <summary>Federation peers for a signed-in operator, including from another device. GET /fed/v1/status stays loopback-only.</summary>
    [HttpGet("peers")]
    public ActionResult<OperatorPeersResponse> Peers()
    {
        if (!Can(OperatorPermissions.Federation)) return Denied();
        Response.Headers.CacheControl = "no-store";
        if (_federation is null) return new OperatorPeersResponse();
        return FromPeers(_federation.StatusJson());
    }

    /// <summary>Recent structured events, with card codes and addresses already left out of the file.</summary>
    [HttpGet("events")] // renamed on merge: ui/operator/logs is the log manager
    public ActionResult<OperatorLogsResponse> Logs()
    {
        if (!Can(OperatorPermissions.Logs)) return Denied();
        Response.Headers.CacheControl = "no-store";
        var dir = _cfg.Value.StructuredLog.Directory;
        return new OperatorLogsResponse { Lines = OperatorLogTail.Read(dir) };
    }

    internal static OperatorPeersResponse FromPeers(JsonObject json)
    {
        var peers = new List<OperatorPeerDto>();
        if (json["peers"] is JsonArray arr)
        {
            foreach (var node in arr)
            {
                if (node is not JsonObject p) continue;
                peers.Add(new OperatorPeerDto
                {
                    Name = Text(p["name"]),
                    ServerId = Text(p["serverId"]),
                    Enabled = Flag(p["enabled"]),
                    Up = Flag(p["up"]),
                    Paused = Flag(p["paused"]),
                    Version = Text(p["version"]),
                    RemoteTickets = Num(p["remoteTickets"]),
                });
            }
        }
        return new OperatorPeersResponse
        {
            SharedQueues = Flag(json["sharedQueues"]),
            ServerId = Text(json["serverId"]),
            RemoteTickets = Num(json["remoteTickets"]),
            PendingRooms = Num(json["pendingRooms"]),
            Peers = peers,
        };
    }

    private static string Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s ?? "" : "";
    private static bool Flag(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    private static int Num(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;
}
