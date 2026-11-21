using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ServerInfinite.Handlers.UI.LmBrowser;
using ServerInfinite.LmRelay;
using ServerInfinite.Models.Config;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;
using WebUIInfinite.Shared.Dto.PlayerList;

namespace ServerInfinite.Controllers.UI;

/// <summary>
/// [exvs2-lobbies 2026-11-18] WebUI server browser + LM list with seats + LM picker (docs/LM-BROWSER.md).
/// GET ui/servers, GET ui/lms (public, masked) and POST ui/lms/{mine,prefer,clear,pair} (card access code + chip id in
/// the JSON body). Same /ui source rules as the rest of the WebUI (LAN only unless Security.AccessMode = Open).
/// </summary>
[ApiController]
[Route("ui")]
public class LmBrowserUiController : BaseController<LmBrowserUiController>
{
    private readonly LmBrowserUiService _svc;
    private readonly ServerBrowserService _servers;
    private readonly ServerBrowserConfigurations _serverCfg;
    private readonly StatusProbe? _probe;
    private readonly PerMinuteLimiter? _limiter;
    private readonly ServerInfinite.Operator.OperatorAccess? _access;

    public LmBrowserUiController(LmBrowserUiService svc, ServerBrowserService servers, IOptions<CardServerConfig> options,
        StatusProbe? probe = null, PerMinuteLimiter? limiter = null, ServerInfinite.Operator.OperatorAccess? access = null)
    {
        _svc = svc;
        _servers = servers;
        _serverCfg = options.Value.LmBrowser.ServerBrowser;
        _probe = probe;
        _limiter = limiter;
        _access = access;
    }

    /// <summary>[2026-11-19] "Add server": check one matchmaker's /status. Players (their own list, kept in their
    /// browser) are rate-limited and can't reach private / local addresses; the operator can check LAN servers.</summary>
    [HttpPost("servers/probe")]
    public async Task<ActionResult<ServerProbeResponse>> Probe([FromBody] ServerProbeRequest r, CancellationToken ct)
    {
        if (!_serverCfg.Enabled || _probe is null || _limiter is null) return NotFound();
        var remote = HttpContext.Connection.RemoteIpAddress;
        var op = _access?.IsOperator(remote, Request.Headers[ServerInfinite.Operator.OperatorAccess.SessionHeader].FirstOrDefault()) == true;
        if (!op && !_limiter.TryTake("probe:" + (remote?.ToString() ?? "?"), _serverCfg.PlayerProbesPerMinute))
            return StatusCode(429, new ServerProbeResponse { Status = "RateLimited", Message = "Too many checks. Wait a minute." });
        var res = await _probe.ProbeAsync(r.Name, r.Url, allowPrivate: op, ct);
        if (res.Item is not null && !string.IsNullOrWhiteSpace(r.Region))
        {
            var reg = ServerBrowserService.RegionFromCode(r.Region.Length > 20 ? r.Region[..20] : r.Region);
            res.Item.RegionCode = reg.code; res.Item.RegionLabel = reg.label;
        }
        return new ServerProbeResponse { Success = res.Outcome == StatusProbe.Outcome.Ok, Status = res.Outcome.ToString(), Message = res.Message, Item = res.Item };
    }

    /// <summary>[2026-11-18] Expand a server: fetch its GET /players through the same SSRF-safe probe as Add server.
    /// Players may pass a URL (their own list); listed/in-use servers can be fetched by name only (this server already
    /// has the address). Private / local addresses are blocked for players.</summary>
    [HttpPost("servers/players")]
    public async Task<ActionResult<PlayerListResponse>> Players([FromBody] ServerProbeRequest r, CancellationToken ct)
    {
        if (!_serverCfg.Enabled || _probe is null || _limiter is null)
            return NotFound();
        var remote = HttpContext.Connection.RemoteIpAddress;
        var op = _access?.IsOperator(remote, Request.Headers[ServerInfinite.Operator.OperatorAccess.SessionHeader].FirstOrDefault()) == true;
        if (!op && !_limiter.TryTake("players:" + (remote?.ToString() ?? "?"), _serverCfg.PlayerProbesPerMinute))
            return StatusCode(429, new PlayerListResponse { Status = "RateLimited", Message = "Too many checks. Wait a minute." });
        var url = r.Url;
        if (string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(r.Name))
        {
            var hit = _servers.Targets.FirstOrDefault(t => string.Equals(t.Name, r.Name.Trim(), StringComparison.OrdinalIgnoreCase));
            url = hit?.StatusUri?.GetLeftPart(UriPartial.Authority);
        }
        if (string.IsNullOrWhiteSpace(url))
            return new PlayerListResponse { Status = "Invalid", Message = "That server isn't in this server's list." };
        var res = await _probe.ProbeAsync(r.Name, url, allowPrivate: op, "/players", ct);
        if (res.Outcome == StatusProbe.Outcome.Ok)
        {
            var list = ServerBrowserService.ApplyPlayers(res.Body);
            if (list is not null) return list;
        }
        return new PlayerListResponse
        {
            Success = false,
            Status = res.Outcome.ToString(),
            Message = res.Message ?? "The player list isn't available on that server.",
        };
    }

    [HttpGet("servers")]
    public async Task<ActionResult<ServerBrowserResponse>> Servers(CancellationToken ct) =>
        _serverCfg.Enabled ? await _servers.GetAsync(ct) : NotFound();

    [HttpGet("lms")]
    public async Task<ActionResult<LmListResponse>> List(CancellationToken ct) =>
        _svc.Enabled ? await _svc.PublicList(ct) : NotFound();

    [HttpPost("lms/mine")]
    public async Task<ActionResult<LmListResponse>> Mine([FromBody] LmMineRequest r, CancellationToken ct) =>
        _svc.Enabled ? await _svc.Mine(r, ct) : NotFound();

    [HttpPost("lms/prefer")]
    public async Task<ActionResult<LmPickResponse>> Prefer([FromBody] LmPickRequest r, CancellationToken ct) =>
        _svc.Enabled ? await _svc.Prefer(r, ct) : NotFound();

    [HttpPost("lms/clear")]
    public async Task<ActionResult<LmPickResponse>> Clear([FromBody] LmClearRequest r, CancellationToken ct) =>
        _svc.Enabled ? await _svc.Clear(r, ct) : NotFound();

    [HttpPost("lms/pairweb")]
    public async Task<ActionResult<LmPickResponse>> PairWeb([FromBody] LmWebPairRequest r, CancellationToken ct) =>
        _svc.Enabled ? await _svc.PairWeb(r, ct) : NotFound();

    [HttpPost("lms/seat")]
    public async Task<ActionResult<LmSeatChangeResponse>> Seat([FromBody] LmSeatRequest r, CancellationToken ct) =>
        _svc.Enabled ? await _svc.SetSeat(r, ct) : NotFound();

    [HttpPost("lms/pair")]
    public ActionResult<LmPairResponse> Pair([FromBody] LmPairRequest r) =>
        _svc.Enabled ? _svc.Pair(r) : NotFound();
}
