using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ServerInfinite.Handlers.UI.LmBrowser;
using ServerInfinite.LmRelay;
using ServerInfinite.Models.Config;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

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

    public LmBrowserUiController(LmBrowserUiService svc, ServerBrowserService servers, IOptions<CardServerConfig> options)
    {
        _svc = svc;
        _servers = servers;
        _serverCfg = options.Value.LmBrowser.ServerBrowser;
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
