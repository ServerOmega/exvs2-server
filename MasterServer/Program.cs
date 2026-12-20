// exvs2-lobbies 2026-11-19: EXVS2 master server, phase 1 (docs/MASTER-SERVER.md).
//   run:              Exvs2MasterServer [--urls http://0.0.0.0:28200] [--Master:DataDir=./data]
//   issue a key:      Exvs2MasterServer keys add "LA matchmaker" [--out la.key]
//   list keys:        Exvs2MasterServer keys list
//   disable/enable:   Exvs2MasterServer keys disable|enable|remove <id>
//   operator login:   Exvs2MasterServer set-password   (reads the password from stdin)
using Exvs2.Master;
using Exvs2.Master.Auth;
using Exvs2.Master.Registry;
using Exvs2.Master.Web;
using Microsoft.Extensions.Options;

if (args.Length > 0 && (args[0] is "keys" or "set-password" or "help" or "--help" or "-h"))
    return MasterCli.Run(args);

var builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<MasterOptions>(builder.Configuration.GetSection("Master"));
builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddSingleton(sp => new KeyStore(sp.GetRequiredService<IOptions<MasterOptions>>().Value.KeysPath, sp.GetRequiredService<IClock>()));
builder.Services.AddSingleton<NonceCache>();
builder.Services.AddSingleton(sp =>
{
    var opt = sp.GetRequiredService<IOptionsMonitor<MasterOptions>>();
    return new SignatureVerifier(sp.GetRequiredService<KeyStore>(), sp.GetRequiredService<NonceCache>(), sp.GetRequiredService<IClock>(),
        () => opt.CurrentValue.MaxClockSkewSeconds);
});
builder.Services.AddSingleton(sp =>
{
    var opt = sp.GetRequiredService<IOptionsMonitor<MasterOptions>>();
    return new ServerRegistry(() => opt.CurrentValue, sp.GetRequiredService<IClock>());
});
builder.Services.AddSingleton<MasterLimiters>();
builder.Services.AddSingleton<ListCache>();
builder.Services.AddSingleton<OperatorAuth>();
builder.Services.AddSingleton(sp => new SharedConfigStore(sp.GetRequiredService<IOptions<MasterOptions>>().Value.SharedConfigPath, sp.GetRequiredService<IClock>()));
builder.Services.AddSingleton<MaintenanceService>();
builder.Services.AddSingleton(sp => new DescriptorStore(sp.GetRequiredService<IClock>(),
    () => sp.GetRequiredService<IOptionsMonitor<MasterOptions>>().CurrentValue.MaxServers * 2));
builder.Services.AddSingleton(sp =>
{
    var bans = Exvs2.Master.Protocol.BanLog.Load(
        Path.Combine(Path.GetFullPath(sp.GetRequiredService<IOptions<MasterOptions>>().Value.DataDir), "bans.json"),
        Exvs2.Master.Protocol.BanLog.NewIssuer("mst-"));
    bans.EnableSigning();   // servers that pull this master verify its rows when a federation peer relays them
    return bans;
});
builder.Services.AddSingleton(sp =>
{
    var g = new GossipService(sp.GetRequiredService<DescriptorStore>(), sp.GetRequiredService<IOptionsMonitor<MasterOptions>>(),
        sp.GetRequiredService<ILogger<GossipService>>(), sp.GetRequiredService<ServerRegistry>());   // [fed-release] relays peers' lists
    g.Bans = sp.GetRequiredService<Exvs2.Master.Protocol.BanLog>();
    return g;
});
builder.Services.AddHostedService(sp => sp.GetRequiredService<GossipService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<MaintenanceService>());
builder.Services.AddSingleton<Exvs2.Master.Boards.BoardAggregator>();   // [2026-12-06 combined board] pulls each server's signed board and merges them
builder.Services.AddHostedService(sp => sp.GetRequiredService<Exvs2.Master.Boards.BoardAggregator>());

var app = builder.Build();

app.Use(async (ctx, next) =>
{
    ctx.Response.Headers.XContentTypeOptions = "nosniff";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    ctx.Response.Headers.XFrameOptions = "DENY";
    if (ctx.Request.Path.StartsWithSegments("/operator") || ctx.Request.Path == "/" || ctx.Request.Path.StartsWithSegments("/index.html"))
        ctx.Response.Headers.ContentSecurityPolicy = "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'";
    await next();
});

var opts = app.Services.GetRequiredService<IOptions<MasterOptions>>().Value;
app.MapGet("/", (IOptionsMonitor<MasterOptions> o) => o.CurrentValue.PublicPage
    ? Results.File(Path.Combine(app.Environment.ContentRootPath, "wwwroot", "index.html"), "text/html; charset=utf-8")
    : Results.Redirect("/operator"));
app.MapGet("/operator", () => Results.File(Path.Combine(app.Environment.ContentRootPath, "wwwroot", "operator.html"), "text/html; charset=utf-8"));
app.UseStaticFiles();
MasterApi.Map(app);

app.Logger.LogInformation("EXVS2 master server: data in {Dir}, {Keys} server key(s)", Path.GetFullPath(opts.DataDir),
    app.Services.GetRequiredService<KeyStore>().List().Count);
app.Run();
return 0;

public partial class Program;
