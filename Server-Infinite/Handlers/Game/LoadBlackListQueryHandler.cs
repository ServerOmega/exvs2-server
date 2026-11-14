using MediatR;
using Microsoft.Extensions.Options;
using nue.protocol.exvs;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Handlers.Game;

public record LoadBlackListQuery(Request Request) : IRequest<Response>;

public class LoadBlackListQueryHandler : IRequestHandler<LoadBlackListQuery, Response>
{
    // exvs2-lobbies: values come from CardServerConfig.LoadBlackList (defaults = upstream's fixed 300/1/300/300/5)
    private readonly LoadBlackListConfigurations _cfg;

    public LoadBlackListQueryHandler(IOptions<CardServerConfig> options)
    {
        _cfg = options.Value.LoadBlackList ?? new LoadBlackListConfigurations();
    }

    public Task<Response> Handle(LoadBlackListQuery request, CancellationToken cancellationToken)
    {
        return Task.FromResult(new Response
        {
            Type = request.Request.Type,
            RequestId = request.Request.RequestId,
            Error = Error.Success,
            load_black_list = new Response.LoadBlackList
            {
                ThresholdDelayedRtt = _cfg.ThresholdDelayedRtt,
                DelayPermitCondition = _cfg.DelayPermitCondition,
                DelayRestrictCondition = _cfg.DelayRestrictCondition,
                MaxBlacklistNum = _cfg.MaxBlacklistNum,
                ThresholdDelayedFrame = _cfg.ThresholdDelayedFrame
            }
        });
    }
}
