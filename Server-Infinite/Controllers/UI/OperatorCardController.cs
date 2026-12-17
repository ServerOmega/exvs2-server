using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Controllers.UI;

/// <summary>Operator card list and edits. A password session is required. The matchmaker is not involved.</summary>
[ApiController]
[Route("ui/operator/cards")]
public class OperatorCardController : ControllerBase
{
    private readonly OperatorAccess _access;
    private readonly OperatorCardService _cards;

    public OperatorCardController(OperatorAccess access, OperatorCardService cards)
    {
        _access = access;
        _cards = cards;
    }

    private bool IsOperator => _access.Can(HttpContext, OperatorPermissions.Cards);
    private bool CanEdit => _access.Can(HttpContext, OperatorPermissions.CardsManage);

    private ObjectResult Denied() => StatusCode(403, new OperatorCardSaveDto
    {
        Message = _access.PasswordSet ? "Sign in with the operator password." : "Open this page on the PC running the server (http://localhost).",
    });

    [HttpGet]
    public ActionResult<OperatorCardPageDto> Search([FromQuery] string? q, [FromQuery] int page = 0)
    {
        if (!IsOperator) return Denied();
        Response.Headers.CacheControl = "no-store";
        return _cards.Search(q, page);
    }

    [HttpGet("{id:int}")]
    public ActionResult<OperatorCardDetailDto> Get(int id)
    {
        if (!IsOperator) return Denied();
        Response.Headers.CacheControl = "no-store";
        var card = _cards.Get(id);
        return card is null ? NotFound(new OperatorCardSaveDto { Message = "No card has that pilot ID." }) : card;
    }

    [HttpGet("{id:int}/export")]
    public ActionResult<OperatorCardDetailDto> Export(int id) => Get(id);

    [HttpPost("{id:int}")]
    public ActionResult<OperatorCardSaveDto> Save(int id, [FromBody] OperatorCardEditRequest body)
    {
        if (!CanEdit) return Denied();
        var saved = _cards.Save(id, body ?? new OperatorCardEditRequest());
        return saved.Success ? saved : BadRequest(saved);
    }

    [HttpPost("{id:int}/lock")]
    public ActionResult<OperatorCardSaveDto> Lock(int id, [FromBody] OperatorCardLockRequest body)
    {
        if (!CanEdit) return Denied();
        var saved = _cards.SetLocked(id, body?.Locked ?? false);
        return saved.Success ? saved : BadRequest(saved);
    }

    [HttpPost("{id:int}/delete")]
    public ActionResult<OperatorCardSaveDto> Delete(int id, [FromBody] OperatorCardDeleteRequest body)
    {
        if (!CanEdit) return Denied();
        var saved = _cards.Delete(id, body?.Confirm ?? false);
        return saved.Success ? saved : BadRequest(saved);
    }

    [HttpPost("import")]
    public ActionResult<OperatorCardSaveDto> Import([FromBody] OperatorCardImportRequest body)
    {
        if (!CanEdit) return Denied();
        var saved = _cards.Import(body ?? new OperatorCardImportRequest());
        return saved.Success ? saved : BadRequest(saved);
    }
}
