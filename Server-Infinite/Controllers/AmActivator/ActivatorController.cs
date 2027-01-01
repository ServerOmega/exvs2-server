using MediatR;
using ServerInfinite.Dtos.Request.AmActivator;
using ServerInfinite.Dtos.Response.AmActivator;

namespace ServerInfinite.Controllers.AmActivator;

using Microsoft.AspNetCore.Mvc;

[ApiController]
[Route("mucha_activation")]
public class ActivatorController : ControllerBase
{
    private readonly IMediator _mediator;

    public ActivatorController(IMediator mediator)
    {
        _mediator = mediator;
    }

    private bool LanOnly()
    {
        var ip = HttpContext.Connection.RemoteIpAddress;
        return ServerInfinite.Lobbies.NetworkAccess.IsLan(ip);
    }
    
    [HttpPost("otk")]
    [Produces("application/json")]
    // This API seemingly only triggered in Test Menu -> Network -> Activation -> One Time Key
    public ActionResult<OneTimeKeyResponse> ObtainOneTimeKey([FromBody] OneTimeKeyRequest oneTimeKeyRequest)
    {
        if (!LanOnly()) return NotFound();
        return new OneTimeKeyResponse()
        {
            Status = 200,
            Message = string.Empty,
            Otk = 80652673,
            Uuid = "b6229b54-e11c-4d41-914a-674c17f6c839",
            ExpiredAt = "2029-01-15T09:49:56Z"
        };
    }
    
    [HttpPost("signature")]
    [Produces("application/json")]
    // This API seemingly only triggered in Test Menu -> Network -> Activation -> One Time Key
    public ActionResult<SignatureResponse> ObtainSignature([FromBody] SignatureRequest signatureRequest)
    {
        if (!LanOnly()) return NotFound();
        return new SignatureResponse()
        {
            Status = 200,
            Message = string.Empty,
            Signature = 1
        };
    }
}