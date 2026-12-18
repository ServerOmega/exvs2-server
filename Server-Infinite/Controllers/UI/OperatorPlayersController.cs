using System.Globalization;
using Exvs2.Master.Protocol;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Matchmaking;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Controllers.UI;

/// <summary>
/// [2026-12-17 operator player list] Operator Players page: online counter, who's on, a player's details, and stopping a
/// player's search. Reads only the cached snapshot (OperatorPlayerList), so refreshing never slows matchmaking.
/// View: permission "players". IPs: also "player_ips". Stop search: "players_manage". Bans and timeouts go through
/// ui/operator/moderation ("moderation"). Every action is written to the audit log.
/// </summary>
[ApiController]
[Route("ui/operator/players")]
public class OperatorPlayersController : ControllerBase
{
    private readonly OperatorAccess _access;
    private readonly OperatorPlayerList _list;
    private readonly Matchmaker? _mm;
    private readonly OperatorAuditLog? _audit;
    private readonly BanLog? _bans;
    private readonly Func<double> _clock;

    public OperatorPlayersController(OperatorAccess access, OperatorPlayerList list, Matchmaker? mm = null, OperatorAuditLog? audit = null,
        BanLog? bans = null, Func<double>? clock = null)
    {
        _access = access;
        _list = list;
        _mm = mm;
        _audit = audit;
        _bans = bans;
        _clock = clock ?? (() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency);
    }

    private ObjectResult Denied(OperatorPrincipal? p) => StatusCode(403, new OperatorPlayersResponse { Message = _access.DeniedMessage(p) });

    [HttpGet]
    public ActionResult<OperatorPlayersResponse> List([FromQuery] string? search, [FromQuery] string? state, [FromQuery] int page = 0, [FromQuery] int pageSize = 50)
    {
        var me = _access.Resolve(HttpContext);
        if (me?.Can(OperatorPermissions.Players) != true) return Denied(me);
        Response.Headers.CacheControl = "no-store";
        var snap = _list.Get();
        var seesIps = me.Can(OperatorPermissions.PlayerIps);
        var (rows, total) = OperatorPlayerList.Query(snap, search, state, page, pageSize);
        return new OperatorPlayersResponse
        {
            Success = true,
            Online = snap.Online, Searching = snap.Searching, InMatch = snap.InMatch, Idle = snap.Idle,
            Total = total, Page = Math.Max(0, page), PageSize = Math.Clamp(pageSize, 10, 200),
            Updated = snap.BuiltUtc.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " UTC",
            CanManage = me.Can(OperatorPermissions.PlayersManage) && _mm is not null,
            CanModerate = me.Can(OperatorPermissions.Moderation),
            SeesIps = seesIps,
            Players = rows.Select(r => Dto(r, seesIps)).ToList(),
        };
    }

    [HttpGet("{pilotId}")]
    public ActionResult<OperatorPlayerDetail> Detail(uint pilotId)
    {
        var me = _access.Resolve(HttpContext);
        if (me?.Can(OperatorPermissions.Players) != true) return StatusCode(403, new OperatorPlayerDetail { Message = _access.DeniedMessage(me) });
        Response.Headers.CacheControl = "no-store";
        var row = _list.Get().Rows.FirstOrDefault(r => r.PilotId == pilotId);
        var id = pilotId.ToString(CultureInfo.InvariantCulture);
        var now = DateTimeOffset.UtcNow;
        var bans = _bans is null || !me.Can(OperatorPermissions.Moderation) ? new List<ModerationRowDto>() : _bans.Snapshot()
            .Where(b => b.Kind is BanLog.KindCardBan or BanLog.KindCardTimeout && !b.Revoked && (b.Until is null || b.Until > now)
                        && (b.Subject == id || b.Subject == "pilot:" + id))
            .Select(b => new ModerationRowDto
            {
                Id = b.Id, Issuer = b.Issuer, Scope = b.Scope, Kind = b.Kind, Subject = b.Subject, Reason = b.Reason,
                Until = b.Until?.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                Own = b.Issuer == BanLog.LocalIssuer || b.Issuer == _bans.Issuer,
                Where = b.Scope == BanLog.ScopeMaster ? "Master list" : "This server",
            }).ToList();
        _audit?.Add(me.Username, "viewed player", PlayerTarget(pilotId, row?.Name));
        return new OperatorPlayerDetail
        {
            Success = row is not null || bans.Count > 0,
            Message = row is null ? "That player isn't online now." : null,
            Player = row is null ? null : Dto(row, me.Can(OperatorPermissions.PlayerIps)),
            Bans = bans,
        };
    }

    [HttpPost("{pilotId}/cancel-search")]
    public ActionResult<OperatorPlayersResponse> CancelSearch(uint pilotId)
    {
        var me = _access.Resolve(HttpContext);
        if (me?.Can(OperatorPermissions.PlayersManage) != true || _mm is null) return Denied(me);
        var name = _list.Get().Rows.FirstOrDefault(r => r.PilotId == pilotId)?.Name;
        var ok = _mm.OperatorCancelSearch(pilotId, _clock());
        _audit?.Add(me.Username, ok ? "stopped search" : "stop search (not searching)", PlayerTarget(pilotId, name));
        return new OperatorPlayersResponse
        {
            Success = ok,
            Message = ok ? "Search stopped. Their game shows the normal \"matching canceled\" message." : "That player isn't searching right now (a room or battle in progress is never stopped).",
        };
    }

    public static string PlayerTarget(uint pilotId, string? name) =>
        string.IsNullOrEmpty(name) ? "pilot " + pilotId.ToString(CultureInfo.InvariantCulture) : $"{name} (pilot {pilotId.ToString(CultureInfo.InvariantCulture)})";

    private static OperatorPlayerRow Dto(OperatorPlayerList.Row r, bool seesIps) => new()
    {
        PilotId = r.PilotId, Name = r.Name, State = r.State, Mode = r.Mode ?? "", Region = r.Region, Level = r.Level, ClassId = r.ClassId,
        Grade = r.Grade, ClientVersion = r.ClientVersion, GameVersion = r.GameVersion,
        Hook = r.HookKey.Length > 8 ? r.HookKey[..8] : r.HookKey, Connection = r.Connection, Activity = r.Activity ?? "",
        OnlineMinutes = (int)(r.OnlineSeconds / 60), Ip = seesIps ? r.Ip : "",
    };
}

/// <summary>[2026-12-17 server accounts] Admin-only audit log: who did what, when.</summary>
[ApiController]
[Route("ui/operator/audit")]
public class OperatorAuditController : ControllerBase
{
    private readonly OperatorAccess _access;
    private readonly OperatorAuditLog _audit;

    public OperatorAuditController(OperatorAccess access, OperatorAuditLog audit)
    {
        _access = access;
        _audit = audit;
    }

    [HttpGet]
    public ActionResult<OperatorAuditResponse> Get([FromQuery] string? search, [FromQuery] int max = 200)
    {
        var me = _access.Resolve(HttpContext);
        if (me?.IsAdmin != true) return StatusCode(403, new OperatorAuditResponse { Message = _access.DeniedMessage(me) });
        Response.Headers.CacheControl = "no-store";
        return new OperatorAuditResponse
        {
            Success = true,
            Entries = _audit.Recent(max, search).Select(e => new OperatorAuditRow
            {
                When = e.Utc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC",
                Who = e.Who, Action = e.Action, Target = e.Target, Detail = e.Detail,
            }).ToList(),
        };
    }
}
