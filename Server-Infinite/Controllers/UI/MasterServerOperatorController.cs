using System.Net;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.MasterList;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Controllers.UI;

/// <summary>[exvs2-lobbies 2026-11-19] Operator only (docs/MASTER-SERVER.md): master server publishing settings and status.
/// Same access rule as the other operator pages. The server key is write-only.</summary>
[ApiController]
[Route("ui/operator/master")]
public class MasterServerOperatorController : BaseController<MasterServerOperatorController>
{
    private readonly OperatorAccess _access;
    private readonly MasterServerService _svc;

    private readonly IHttpClientFactory _http;
    private readonly Microsoft.Extensions.Options.IOptions<ServerInfinite.Models.Config.CardServerConfig> _cfg;

    public MasterServerOperatorController(OperatorAccess access, MasterServerService svc, IHttpClientFactory http,
        Microsoft.Extensions.Options.IOptions<ServerInfinite.Models.Config.CardServerConfig> cfg)
    {
        _access = access;
        _svc = svc;
        _http = http;
        _cfg = cfg;
    }

    private IPAddress? Remote => HttpContext.Connection.RemoteIpAddress;
    private string? Session => Request.Headers[OperatorAccess.SessionHeader].FirstOrDefault();
    private bool IsOperator => _access.HasSession(Session);
    private bool IsLoopback => _access.IsLoopbackOperator(Remote);

    private ObjectResult NotOperator() => StatusCode(403, new MasterServerSaveResponse
    {
        Status = "NotOperator",
        Messages = { _access.PasswordSet ? "Sign in with the operator password." : "Open this page on the PC running the server (http://localhost)." },
    });

    [HttpGet]
    public ActionResult<MasterServerView> Get() => IsOperator ? _svc.View(IsLoopback) : NotOperator();

    [HttpPost]
    public ActionResult<MasterServerSaveResponse> Save([FromBody] MasterServerSettingsRequest r) => IsOperator ? _svc.Save(r, IsLoopback) : NotOperator();

    /// <summary>[2026-11-20 region] Operator clicked "Look up": one request from this server to the lookup URL, which
    /// sees only this server's own address. Never automatic, never a player's address. Saves nothing.</summary>
    [HttpPost("region-lookup")]
    public async Task<ActionResult<RegionLookupResponse>> RegionLookup(CancellationToken ct)
    {
        if (!IsOperator) return StatusCode(403, new RegionLookupResponse { Error = "Operator only." });
        var (code, country, error) = await RegionSuggest.LookupAsync(_http.CreateClient("region-lookup"), _cfg.Value.RegionLookupUrl, ct);
        return new RegionLookupResponse { Success = error is null, Code = code, Country = country, Error = error };
    }

    [HttpPost("publish")]
    public ActionResult<MasterServerSaveResponse> Publish() => IsOperator ? _svc.PublishNow(IsLoopback) : NotOperator();

    [HttpPost("config-sync/toggle")]
    public ActionResult<MasterServerSaveResponse> ToggleConfigSync([FromBody] MasterConfigSyncToggleRequest r) =>
        IsOperator ? _svc.ToggleConfigSync(r.Enabled, IsLoopback) : NotOperator();

    [HttpPost("config-sync/now")]
    public async Task<ActionResult<MasterServerSaveResponse>> SyncConfigNow(CancellationToken ct) =>
        IsOperator ? await _svc.SyncConfigNowAsync(IsLoopback, ct) : NotOperator();
}
