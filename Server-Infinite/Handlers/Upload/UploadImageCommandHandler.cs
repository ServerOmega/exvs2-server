using MediatR;
using Microsoft.EntityFrameworkCore;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Cards.Upload;
using ServerInfinite.Persistence;

namespace ServerInfinite.Handlers.Upload;

public record UploadImageCommand(string CardId, string AccessToken, HttpRequest HttpRequest) : IRequest<string>;

public class UploadImageCommandHandler : IRequestHandler<UploadImageCommand, string>
{
    private readonly ServerDbContext _context;
    private readonly IConfiguration _config;

    public UploadImageCommandHandler(ServerDbContext context, IConfiguration config)
    {
        _context = context;
        _config = config;
    }
    
    public async Task<string> Handle(UploadImageCommand request, CancellationToken cancellationToken)
    {
        if (_config.GetValue<bool>("CardServerConfig:IgnoreUploadSaving"))
        {
            return await Task.FromResult("Done");
        }
        
        // [2026-11-24 security audit M6] route values become a file name: safe characters only
        if (!UploadSafety.IsId(request.CardId) || !UploadSafety.IsToken(request.AccessToken))
            throw new BadHttpRequestException("invalid image upload name", StatusCodes.Status400BadRequest);

        var cardProfile = _context.CardProfiles
            .Include(x => x.UploadImages)
            .FirstOrDefault(x => x.Id.ToString() == request.CardId 
                 && x.UploadToken == request.AccessToken 
                 && x.UploadTokenExpiry >= DateTime.Now.AddMinutes(-1) 
                 && x.UploadTokenExpiry < DateTime.Now.AddMinutes(2)
            );

        if (cardProfile is null)
        {
            throw new NullReferenceException("Card Profile is invalid");
        }

        var fileName = request.CardId + "_" + request.AccessToken + ".jpg";
        
        cardProfile.UploadImages.Add(new UploadImage
        {
            Filename = fileName
        });
        
        var byteArray = await UploadSafety.ReadBodyAsync(request.HttpRequest, UploadSafety.MaxImageBytes, cancellationToken);

        var folderPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "uploadimage");
        var targetPath = UploadSafety.PathInside(folderPath, fileName) ??
                         throw new BadHttpRequestException("invalid image upload name", StatusCodes.Status400BadRequest);
        Directory.CreateDirectory(folderPath);
        
        await using StreamWriter outputFile = new StreamWriter(targetPath);
        outputFile.BaseStream.Write(byteArray, 0, byteArray.Length);

        cardProfile.UploadToken = Guid.NewGuid().ToString("n").Substring(0, 16);
        cardProfile.UploadTokenExpiry = DateTime.Now;
        
        _context.SaveChanges();

        return await Task.FromResult("Done");
    }
}