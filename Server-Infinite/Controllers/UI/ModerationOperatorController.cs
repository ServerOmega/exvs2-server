using System.Globalization;
using System.Net;
using Exvs2.Master.Protocol;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Moderation;
using ServerInfinite.Operator;
using ServerInfinite.Persistence;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Controllers.UI;

/// <summary>Operator ban list: card bans, card timeouts, IP bans, and master-server bans. Loopback or an operator session.</summary>
[ApiController]
[Route("ui/operator/moderation")]
public class ModerationOperatorController : ControllerBase
{
    private readonly OperatorAccess _access;
    private readonly BanLog _log;
    private readonly ModerationGate _gate;
    private readonly ModerationSync _sync;
    private readonly ServerDbContext? _db;

    private readonly OperatorAuditLog? _audit;

    public ModerationOperatorController(OperatorAccess access, BanLog log, ModerationGate gate, ModerationSync sync, ServerDbContext? db = null,
        OperatorAuditLog? audit = null)
    {
        _audit = audit;
        _access = access;
        _log = log;
        _gate = gate;
        _sync = sync;
        _db = db;
    }

    private bool IsOperator => _access.Can(HttpContext, OperatorPermissions.Moderation);
    private bool SeesIps => _access.Can(HttpContext, OperatorPermissions.PlayerIps);

    private ObjectResult Denied() => StatusCode(403, new OperatorSaveResponse
    {
        Status = "NotOperator",
        Messages = { _access.DeniedMessage(HttpContext) },
    });

    private ObjectResult IpDenied() => StatusCode(403, new OperatorSaveResponse
    {
        Status = "NotOperator",
        Messages = { "Your account can't see player IP addresses, so it can't add or remove IP bans. Ask an admin." },
    });

    [HttpGet]
    public ActionResult<ModerationListResponse> List()
    {
        if (!IsOperator) return Denied();
        var seesIps = SeesIps;
        var now = DateTimeOffset.UtcNow;
        var rows = _log.Snapshot()
            .Where(r => r.Kind != BanLog.KindLift && !r.Revoked && (r.Until is null || r.Until > now))
            .OrderByDescending(r => r.Updated)
            .Select(r => new ModerationRowDto
            {
                Id = r.Id,
                Issuer = r.Issuer,
                Scope = r.Scope,
                Kind = r.Kind,
                // [2026-12-17 server accounts] Player IPs only with the "See player IP addresses" permission.
                Subject = r.Kind == BanLog.KindIpBan && !seesIps ? "(hidden)" : r.Subject,
                Reason = r.Reason,
                Until = r.Until?.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                Ended = r.Revoked || (r.Until is { } end && end <= now),
                Own = r.Issuer == BanLog.LocalIssuer || r.Issuer == _log.Issuer,
                Where = r.Scope == BanLog.ScopeMaster
                    ? (r.Issuer == _log.Issuer ? "Master list (this server)" : "Master list")
                    : "This server",
            })
            .ToList();
        return new ModerationListResponse { Rows = rows };
    }

    [HttpPost]
    public ActionResult<OperatorSaveResponse> Add([FromBody] ModerationAddRequest r)
    {
        if (!IsOperator) return Denied();
        if (r.Kind == BanLog.KindIpBan && !SeesIps) return IpDenied();
        DateTimeOffset? until = null;
        if (r.Kind == BanLog.KindCardTimeout)
            until = DateTimeOffset.UtcNow.AddMinutes(Math.Clamp(r.Minutes, 0, 525600));
        var (ok, error, _) = _log.Add(r.Scope, r.Kind, r.Subject, r.Reason, until, _gate.Aliases(r.Kind, r.Subject, _db));
        if (!ok) return StatusCode(400, new OperatorSaveResponse { Status = "Bad", Messages = { error } });
        _audit?.Add(_access.Resolve(HttpContext)?.Username ?? "?", "added " + r.Kind, r.Kind == BanLog.KindIpBan ? "(IP address)" : r.Subject,
            $"{(until is null ? "permanent" : "until " + until.Value.ToString("yyyy-MM-dd HH:mm") + " UTC")}; {r.Scope}; reason: {r.Reason}");
        if (r.Scope == BanLog.ScopeMaster) _sync.Touch();
        return new OperatorSaveResponse { Status = "Ok", Messages = { "Saved." } };
    }

    [HttpPost("remove")]
    public ActionResult<OperatorSaveResponse> Remove([FromBody] ModerationRemoveRequest r)
    {
        if (!IsOperator) return Denied();
        if (!SeesIps && _log.Snapshot().Any(x => x.Id == r.Id && x.Issuer == r.Issuer && x.Kind == BanLog.KindIpBan)) return IpDenied();
        var (ok, error, row) = _log.Remove(r.Issuer, r.Id);
        if (!ok) return StatusCode(400, new OperatorSaveResponse { Status = "Bad", Messages = { error } });
        _audit?.Add(_access.Resolve(HttpContext)?.Username ?? "?", "removed " + (row?.Kind ?? "ban"), row?.Kind == BanLog.KindIpBan ? "(IP address)" : row?.Subject ?? r.Id);
        if (row is { Scope: BanLog.ScopeMaster }) _sync.Touch();
        return new OperatorSaveResponse { Status = "Ok", Messages = { row?.Kind == BanLog.KindLift ? "Unban sent to the other servers." : "Removed." } };
    }
}
