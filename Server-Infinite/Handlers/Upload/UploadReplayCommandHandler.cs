using MediatR;
using Microsoft.EntityFrameworkCore;
using ServerInfinite.Persistence;

namespace ServerInfinite.Handlers.Upload;

public record UploadReplayCommand(string PlayerId, string ReplayTime, HttpRequest HttpRequest) : IRequest<string>;

public class UploadReplayCommandHandler : IRequestHandler<UploadReplayCommand, string>
{
    private readonly ILogger<UploadReplayCommandHandler> _logger;
    private readonly ServerDbContext _context;
    private readonly IConfiguration _config;
    private readonly ReplayUploadGate? _gate;
    private readonly Microsoft.AspNetCore.Http.IHttpContextAccessor? _http;

    public UploadReplayCommandHandler(ILogger<UploadReplayCommandHandler> logger, ServerDbContext context, IConfiguration config,
        ReplayUploadGate? gate = null, Microsoft.AspNetCore.Http.IHttpContextAccessor? http = null)
    {
        _logger = logger;
        _context = context;
        _config = config;
        _gate = gate;
        _http = http;
    }
    
    public async Task<string> Handle(UploadReplayCommand request, CancellationToken cancellationToken)
    {
        // [2026-11-24 security audit M6] route values become a file name: safe characters only
        if (!UploadSafety.IsId(request.PlayerId) || !UploadSafety.IsToken(request.ReplayTime))
            throw new BadHttpRequestException("invalid replay upload name", StatusCodes.Status400BadRequest);
        if (_gate is not null && !_gate.Allow(request.PlayerId, request.ReplayTime, ReplayUploadGate.SourceOf(_http?.HttpContext)))
            throw new BadHttpRequestException("replay upload was not issued to this cabinet", StatusCodes.Status403Forbidden);
        var fileName = "0_" + request.ReplayTime + ".json";
        
        if (request.PlayerId == "0")
        {
            if (request.ReplayTime == "0")
            {
                return await Task.FromResult("Done");   
            }
            
            _logger.LogInformation("Seemingly an auto upload Replay from LM, keep processing...");
            await SaveUploadedReplay(request, fileName);
            
            return await Task.FromResult("Done");
        }
        
        var cardProfile = _context.CardProfiles
            .Include(x => x.UploadImages)
            .FirstOrDefault(x => x.Id.ToString() == request.PlayerId);
        
        if (cardProfile is null)
        {
            throw new NullReferenceException("Card Profile is invalid");
        }

        fileName = request.PlayerId + "_" + request.ReplayTime + ".json";
        
        await SaveUploadedReplay(request, fileName);

        return await Task.FromResult("Done");
    }

    private async Task SaveUploadedReplay(UploadReplayCommand request, string fileName)
    {
        var byteArray = await UploadSafety.ReadBodyAsync(request.HttpRequest, UploadSafety.MaxReplayBytes, request.HttpRequest.HttpContext.RequestAborted);

        var folderPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "replay");
        var targetPath = UploadSafety.PathInside(folderPath, fileName) ??
                         throw new BadHttpRequestException("invalid replay upload name", StatusCodes.Status400BadRequest);
        Directory.CreateDirectory(folderPath);

        await using StreamWriter outputFile = new StreamWriter(targetPath);
        outputFile.BaseStream.Write(byteArray, 0, byteArray.Length);
    }
}