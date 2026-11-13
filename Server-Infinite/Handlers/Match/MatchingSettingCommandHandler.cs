using MediatR;
using nue.protocol.mms;

namespace ServerInfinite.Handlers.Match;

public record MatchingSettingCommand(Request Request) : IRequest<Response>;

public class MatchingSettingCommandHandler : IRequestHandler<MatchingSettingCommand, Response>
{
    public Task<Response> Handle(MatchingSettingCommand request, CancellationToken cancellationToken)
    {
        var response = new Response
        {
            Type = request.Request.Type,
            RequestId = request.Request.RequestId,
            Code = ErrorCode.Success,
            matching_setting = new Response.MatchingSetting() // exvs2-lobbies: always include the submessage
        };

        return Task.FromResult(response);
    }
}