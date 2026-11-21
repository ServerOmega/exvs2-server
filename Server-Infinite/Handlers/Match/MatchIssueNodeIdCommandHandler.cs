using MediatR;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;

namespace ServerInfinite.Handlers.Match;

public record MatchIssueNodeIdCommand(Request Request) : IRequest<Response>;

/// <summary>
/// exvs2-lobbies: was "always [1]". The cabinet asks for issue_count = 2 and rejects replies with fewer
/// ids; ids must be globally unique because each cabinet finds itself in CheckMatching by node_id.
/// </summary>
public class MatchIssueNodeIdCommandHandler : IRequestHandler<MatchIssueNodeIdCommand, Response>
{
    private readonly INodeIdAllocator _ids;
    private readonly ILogger<MatchIssueNodeIdCommandHandler> _logger;
    private readonly Matchmaker? _mm;

    public MatchIssueNodeIdCommandHandler(INodeIdAllocator ids, ILogger<MatchIssueNodeIdCommandHandler> logger,
        Matchmaker? mm = null)
    {
        _ids = ids;
        _logger = logger;
        _mm = mm;
    }

    public Task<Response> Handle(MatchIssueNodeIdCommand request, CancellationToken cancellationToken)
    {
        var count = (int)Math.Clamp(request.Request.issue_node_id?.IssueCount ?? 1u, 1u, 16u);
        var ids = _ids.Take(count);
        _mm?.RegisterIssued(ids);   // ids[1] = this cabinet's CPU seat node id
        _logger.LogInformation("MMS IssueNodeId x{Count} -> [{Ids}]", count, string.Join(",", ids));

        return Task.FromResult(new Response
        {
            Type = request.Request.Type,
            RequestId = request.Request.RequestId ?? "",
            Code = ErrorCode.Success,
            issue_node_id = new Response.IssueNodeId { NodeIds = ids }
        });
    }
}
