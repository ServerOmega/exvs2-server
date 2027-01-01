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
    private readonly ServerInfinite.Matchmaking.Matchmaker? _mm;
    private readonly ServerInfinite.Matchmaking.MmsTrace? _trace;
    
    public MatchController(IMediator mediator, ServerInfinite.Matchmaking.Matchmaker? mm = null,
        ServerInfinite.Matchmaking.MmsTrace? trace = null)
    {
        _mediator = mediator;
        _mm = mm;
        _trace = trace;
    }
    
    // exvs2-lobbies: "/mms" is an alias so a MatchUrl written for the Python server also works here.
    [Route("match")]
    [Route("mms")]
    [HttpPost]
    [RequestSizeLimit(256 * 1024)]
    [Produces("application/protobuf")]
    public async Task<IActionResult> Match([FromBody] Request request)
    {
        Logger.LogInformation("Request is {Request}", request.Stringify());
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        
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
        
        TracePostMatch(request, response, started);
        return Ok(response);
    }

    // exvs2-lobbies post-match trace: MMS-POST line for a recently matched cabinet, MMS-UNHANDLED for unknown methods
    private void TracePostMatch(Request request, Response response, long started)
    {
        if (_trace == null) return;
        try
        {
            var src = HttpContext?.Connection.RemoteIpAddress;
            if (src is { IsIPv4MappedToIPv6: true }) src = src.MapToIPv4();
            var now = MmsClock.Now;
            var ms = (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            var node = ServerInfinite.Matchmaking.MmsTrace.NodeOf(request);
            var ctx = _mm?.PostMatchContext(node, src?.ToString(), now);
            var pair = _mm?.PairSearchContext(node, now);
            var line = _trace.Line(request, response, src?.ToString(), ctx, ms, now, pair);
            if (line == null) return;
            if (line.StartsWith("MMS-UNHANDLED")) Logger.LogWarning("{Line}", line);
            else Logger.LogInformation("{Line}", line);
        }
        catch (Exception e)
        {
            Logger.LogDebug("post-match trace failed: {Error}", e.Message);
        }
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