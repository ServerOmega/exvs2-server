using System.Net;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.GameFolders;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Controllers.UI;

/// <summary>
/// [exvs2-lobbies 2026-11-19] Operator game folders (Settings → Game folders, setup step): list, add / rename / remove,
/// preview, apply, undo, and a folder browser. Operator only (this PC or the operator password); players get 403.
/// </summary>
[ApiController]
[Route("ui/operator/games")]
public class GameFoldersController : BaseController<GameFoldersController>
{
    private readonly OperatorAccess _access;
    private readonly GameFoldersService _svc;

    public GameFoldersController(OperatorAccess access, GameFoldersService svc)
    {
        _access = access;
        _svc = svc;
    }

    private bool IsOperator => _access.IsOperator(HttpContext.Connection.RemoteIpAddress, Request.Headers[OperatorAccess.SessionHeader].FirstOrDefault());

    private ObjectResult NotOperator() => StatusCode(403, new GameCabChangeResponse
    {
        Status = "NotOperator",
        Messages = { _access.PasswordSet ? "Sign in with the operator password." : "Open this page on the PC running the server (http://localhost)." },
    });

    [HttpGet("")]
    public ActionResult<GameFolderListResponse> List() => IsOperator ? _svc.List() : NotOperator();

    [HttpPost("folders")]
    public ActionResult<GameFolderListResponse> Folders([FromBody] GameFolderEditRequest r) => IsOperator ? _svc.EditFolders(r) : NotOperator();

    [HttpPost("preview")]
    public ActionResult<GameCabChangeResponse> Preview([FromBody] GameCabChangeRequest r) => IsOperator ? _svc.Preview(r) : NotOperator();

    [HttpPost("apply")]
    public ActionResult<GameCabChangeResponse> Apply([FromBody] GameCabChangeRequest r) => IsOperator ? _svc.Apply(r) : NotOperator();

    [HttpPost("undo")]
    public ActionResult<GameCabChangeResponse> Undo([FromBody] GameCabNameRequest r) => IsOperator ? _svc.Undo(r.Name) : NotOperator();

    [HttpGet("browse")]
    public ActionResult<GameBrowseResponse> Browse([FromQuery] string? path) => IsOperator ? _svc.Browse(path) : NotOperator();
}
