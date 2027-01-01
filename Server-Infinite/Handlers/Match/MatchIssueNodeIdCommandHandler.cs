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
    private readonly IHttpContextAccessor? _http;
    private readonly ServerInfinite.Moderation.ModerationGate? _moderation;

    public MatchIssueNodeIdCommandHandler(INodeIdAllocator ids, ILogger<MatchIssueNodeIdCommandHandler> logger,
        Matchmaker? mm = null, IHttpContextAccessor? http = null,
        ServerInfinite.Moderation.ModerationGate? moderation = null)
    {
        _ids = ids;
        _logger = logger;
        _mm = mm;
        _http = http;
        _moderation = moderation;
    }

    public Task<Response> Handle(MatchIssueNodeIdCommand request, CancellationToken cancellationToken)
    {
        var src = MmsClock.Source(_http);
        var blocked = _moderation?.ForMatch(src, null, null);
        if (blocked is not null)
        {
            if (_http?.HttpContext is { } http) blocked.WriteHeaders(http.Response);
            _logger.LogInformation("moderation: refused IssueNodeId ({Code}) src={Src}",
                blocked.Error, ServerInfinite.Lobbies.NetworkAccess.MaskIp(src));
            return Task.FromResult(new Response
            {
                Type = request.Request.Type,
                RequestId = request.Request.RequestId ?? "",
                Code = ErrorCode.ErrMaintenance,
                issue_node_id = new Response.IssueNodeId()
            });
        }
        var count = (int)Math.Clamp(request.Request.issue_node_id?.IssueCount ?? 1u, 1u, 16u);
        var ids = _ids.Take(count);
        // ids[1] = this cabinet's CPU seat node id; also close leftover rooms for this public IP
        _mm?.RegisterIssued(ids, MmsClock.Source(_http), MmsClock.Now);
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
