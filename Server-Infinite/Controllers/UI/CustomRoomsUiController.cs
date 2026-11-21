using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Handlers.UI.CustomRooms;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Controllers.UI;

/// <summary>
/// [exvs2-lobbies 2026-11-17] Rooms page API (card server WebUI): make Custom Match room codes, join by code, leave,
/// close. Every call is a POST with the card's access code and chip id in the JSON body (never in URLs / request log).
/// </summary>
[ApiController]
[Route("ui/rooms")]
public class CustomRoomsUiController : BaseController<CustomRoomsUiController>
{
    private readonly CustomRoomsUiService _svc;

    public CustomRoomsUiController(CustomRoomsUiService svc) => _svc = svc;

    [HttpPost("list")]
    public async Task<ActionResult<RoomsListResponse>> List([FromBody] RoomsListRequest r, CancellationToken ct) =>
        _svc.Enabled ? await _svc.List(r, ct) : NotFound();

    [HttpPost("create")]
    public async Task<ActionResult<RoomActionResponse>> Create([FromBody] RoomCreateRequest r, CancellationToken ct) =>
        _svc.Enabled ? await _svc.Create(r, ct) : NotFound();

    [HttpPost("join")]
    public async Task<ActionResult<RoomActionResponse>> Join([FromBody] RoomCodeRequest r, CancellationToken ct) =>
        _svc.Enabled ? await _svc.Join(r, ct) : NotFound();

    [HttpPost("select")]
    public async Task<ActionResult<RoomActionResponse>> Select([FromBody] RoomCodeRequest r, CancellationToken ct) =>
        _svc.Enabled ? await _svc.Select(r, ct) : NotFound();

    [HttpPost("leave")]
    public async Task<ActionResult<RoomActionResponse>> Leave([FromBody] RoomCodeRequest r, CancellationToken ct) =>
        _svc.Enabled ? await _svc.Leave(r, ct) : NotFound();

    [HttpPost("close")]
    public async Task<ActionResult<RoomActionResponse>> Close([FromBody] RoomCodeRequest r, CancellationToken ct) =>
        _svc.Enabled ? await _svc.Close(r, ct) : NotFound();
}
