using MediatR;
using Microsoft.AspNetCore.Mvc;
using nue.protocol.mms;
using ServerInfinite.Handlers.Match;
using Swan.Formatters;

namespace ServerInfinite.Controllers;

[ApiExplorerSettings(IgnoreApi = true)]
public class MatchController : BaseController<MatchController>
{
    private readonly IMediator _mediator;
    
    public MatchController(IMediator mediator)
    {
        _mediator = mediator;
    }
    
    // exvs2-lobbies: "/mms" is an alias so a MatchUrl written for the Python server also works here.
    [Route("match")]
    [Route("mms")]
    [HttpPost]
    [Produces("application/protobuf")]
    public async Task<IActionResult> Match([FromBody] Request request)
    {
        Logger.LogInformation("Request is {Request}", request.Stringify());
        
        var response = request.Type switch
        {
            MethodType.Ping => await _mediator.Send(new MatchPingCommand(request)),
            MethodType.IssueNodeId => await _mediator.Send(new MatchIssueNodeIdCommand(request)),
            MethodType.MatchingSetting => await _mediator.Send(new MatchingSettingCommand(request)),
            MethodType.EntryMatching => await _mediator.Send(new EntryMatchingCommand(request)),
            MethodType.CheckMatching => await _mediator.Send(new CheckMatchingCommand(request)),
            MethodType.CancelMatching => await _mediator.Send(new CancelMatchingCommand(request)),
            _ => UnhandledResponse(request)
        };
        
        return Ok(response);
    }
    
    private Response UnhandledResponse(Request request)
    {
        return new Response
        {
            Type = request.Type,
            RequestId = request.RequestId ?? "",
            Code = ErrorCode.ErrRequest
        };
    }
}