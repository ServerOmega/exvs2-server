using System.Net;
using System.Text;
using System.Text.Json;
using Exvs2.Master.Protocol;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using nue.protocol.mms;
using ServerInfinite.Controllers;
using ServerInfinite.Handlers.Match;
using ServerInfinite.Lobbies;
using ServerInfinite.Matchmaking;
using ServerInfinite.Middlewares;
using ServerInfinite.Models.Config;
using ServerInfinite.Moderation;
using ServerInfinite.Operator;
using Xunit;

namespace Server.Tests;

/// <summary>PublicMatchmaker must answer POST /moderation/v1/check so a banned Client can show the banner,
/// without opening the rest of /moderation or leaking other players' ban rows.</summary>
public class ModerationCheckAccessTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mod-check-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private BanLog NewLog() => BanLog.Load(Path.Combine(_dir, Guid.NewGuid().ToString("n") + ".json"), "srv1-aaaaaaaaaaaaaaaaaaaa");

    private static ModerationGate Gate(BanLog log) => new(log, new EmptyScopes());

    private sealed class EmptyScopes : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new InvalidOperationException("no database in this test");
    }

    private static CardServerConfig PublicCfg(int perMinute = 600, int burst = 80)
    {
        var c = new CardServerConfig();
        c.Security.AccessMode = "PublicMatchmaker";
        c.Security.ModerationCheckRequestsPerMinute = perMinute;
        c.Security.ModerationCheckBurst = burst;
        c.Security.ExemptLoopbackFromRateLimit = true;
        return c;
    }

    private static async Task<(int Status, bool Reached)> Hit(CardServerConfig cfg, string path, string method, string ip)
    {
        var reached = false;
        var mw = new SecurityGuardMiddleware(_ => { reached = true; return Task.CompletedTask; },
            Options.Create(cfg), NullLogger<SecurityGuardMiddleware>.Instance);
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = path;
        ctx.Request.Method = method;
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        await mw.InvokeAsync(ctx);
        return (ctx.Response.StatusCode, reached);
    }

    [Fact]
    public async Task PublicMatchmaker_AllowsPostBanCheck_AndStillRefusesOtherProtectedPaths()
    {
        var cfg = PublicCfg();
        var internet = "198.51.100.20";
        var allowed = await Hit(cfg, "/moderation/v1/check", "POST", internet);
        Assert.True(allowed.Reached);
        Assert.NotEqual(403, allowed.Status);

        foreach (var (path, method) in new[]
        {
            ("/moderation/v1/check", "GET"),
            ("/moderation", "GET"),
            ("/moderation/v1", "POST"),
            ("/ui/operator/moderation", "GET"),
            ("/ui/card/getAll", "GET"),
            ("/", "GET"),
            ("/game", "POST"),
        })
        {
            var refused = await Hit(cfg, path, method, internet);
            Assert.False(refused.Reached, path + " " + method);
            Assert.Equal(403, refused.Status);
        }

        var match = await Hit(cfg, "/match", "POST", internet);
        Assert.True(match.Reached);
    }

    [Fact]
    public async Task BanCheck_RateLimit_Returns429AfterTheBurst()
    {
        var cfg = PublicCfg(perMinute: 60, burst: 2);
        var reached = 0;
        var mw = new SecurityGuardMiddleware(_ => { reached++; return Task.CompletedTask; },
            Options.Create(cfg), NullLogger<SecurityGuardMiddleware>.Instance);

        async Task<int> Post()
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Path = "/moderation/v1/check";
            ctx.Request.Method = "POST";
            ctx.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.40");
            await mw.InvokeAsync(ctx);
            return ctx.Response.StatusCode;
        }

        Assert.Equal(200, await Post());
        Assert.Equal(200, await Post());
        Assert.Equal(429, await Post());
        Assert.Equal(2, reached);

        var other = new DefaultHttpContext();
        other.Request.Path = "/moderation/v1/check";
        other.Request.Method = "POST";
        other.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.41");
        await mw.InvokeAsync(other);
        Assert.Equal(200, other.Response.StatusCode);
    }

    [Fact]
    public void Check_ReturnsTheBanForABannedCardOrIp_AndDoesNotListOtherBans()
    {
        var log = NewLog();
        Assert.True(log.Add(BanLog.ScopeLocal, BanLog.KindCardBan, "TESTCARD01", "Cheating", null).Ok);
        Assert.True(log.Add(BanLog.ScopeLocal, BanLog.KindIpBan, "203.0.113.10", "Shared cabinet", null).Ok);
        Assert.True(log.Add(BanLog.ScopeLocal, BanLog.KindCardBan, "OTHERCARD99", "Someone else", null).Ok);
        var gate = Gate(log);

        var card = Check(gate, "198.51.100.8", "TESTCARD01", 0);
        Assert.True(card.Blocked);
        Assert.Equal("card_banned", card.Error);
        Assert.Equal("Cheating", card.Reason);
        Assert.Contains("Cheating", card.Message);
        var cardJson = JsonSerializer.Serialize(card, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("TESTCARD01", cardJson);
        Assert.DoesNotContain("OTHERCARD99", cardJson);
        Assert.DoesNotContain("Someone else", cardJson);
        Assert.DoesNotContain("203.0.113.10", cardJson);
        Assert.DoesNotContain("hashes", cardJson, StringComparison.OrdinalIgnoreCase);

        var ip = Check(gate, "203.0.113.10", null, 0);
        Assert.True(ip.Blocked);
        Assert.Equal("ip_banned", ip.Error);
        Assert.Contains("Shared cabinet", ip.Message);

        var clear = Check(gate, "198.51.100.8", "CLEANCARD1", 0);
        Assert.False(clear.Blocked);
        Assert.Null(clear.Error);
        Assert.Null(clear.Reason);
        var clearJson = JsonSerializer.Serialize(clear, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("OTHERCARD99", clearJson);
        Assert.DoesNotContain("TESTCARD01", clearJson);
        Assert.Contains("\"blocked\":false", clearJson.Replace(" ", ""));
    }

    [Fact]
    public void OperatorAllowlist_DoesNotTreatTheBanCheckAsAnOperatorPage()
    {
        Assert.False(OperatorAllowlistMiddleware.IsOperatorPath("/moderation/v1/check"));
        Assert.False(OperatorAllowlistMiddleware.IsOperatorPath("/moderation/v1/check/"));
        Assert.True(OperatorAllowlistMiddleware.IsOperatorPath("/moderation"));
        Assert.True(OperatorAllowlistMiddleware.IsOperatorPath("/ui/operator/moderation"));
    }

    [Fact]
    public async Task BannedQueueEntry_IsRefusedAndLoggedWithMaskedAddress()
    {
        var log = NewLog();
        Assert.True(log.Add(BanLog.ScopeLocal, BanLog.KindCardBan, "77", "Griefing", null).Ok);
        var gate = Gate(log);
        var lines = new List<string>();
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.77");
        var handler = new EntryMatchingCommandHandler(
            new Matchmaker(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1) { StaleAfter = 1e6 },
            Options.Create(new CardServerConfig()),
            new FixedHttp { HttpContext = http },
            gate,
            new ListLogger<EntryMatchingCommandHandler>(lines));

        var entry = new Request.EntryMatching
        {
            ApplyId = 1,
            Myclient = new Client { NodeId = 9, PcbSerial = "SIM9", LocId = "L9", PrefCode = 13, GlobalIpaddress = "" },
            MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = 77 },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = 20 },
        };
        entry.Groups.Add(new Request.EntryMatching.Group { Client = entry.Myclient, Player = new Player { BanapassportAmId = 77 } });
        var reply = await handler.Handle(new EntryMatchingCommand(new Request { Type = MethodType.EntryMatching, entry_matching = entry }), CancellationToken.None);
        Assert.Equal(ErrorCode.ErrMaintenance, reply.Code);
        Assert.Contains(lines, l => l.Contains("moderation: refused a queue entry") && l.Contains("card_banned") && l.Contains("am=77"));
        Assert.Contains(lines, l => l.Contains("203.0.x.x"));
        Assert.DoesNotContain(lines, l => l.Contains("203.0.113.77"));
    }

    [Fact]
    public async Task LeaderboardSubmit_SkipsABannedPilotAndKeepsTheRest()
    {
        var bans = NewLog();
        Assert.True(bans.Add(BanLog.ScopeLocal, BanLog.KindCardBan, "7000001", "Cheating", null).Ok);
        var gate = Gate(bans);
        var store = new LeaderboardStore { MinMatches = 1, MinSubmitInterval = TimeSpan.Zero };
        var cfg = new CardServerConfig();
        cfg.Leaderboard.Enabled = true;
        cfg.Leaderboard.AcceptSubmissions = true;
        var ctl = new LeaderboardTagController(store, Options.Create(cfg), gate);
        var http = new DefaultHttpContext();
        var body = JsonSerializer.Serialize(new
        {
            version = 1,
            serverId = 7,
            generatedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            full = true,
            entries = new object[]
            {
                new { key = "a".PadLeft(32, '0'), pilotId = 7_000_001u, name = "Banned", mix = new { wins = 6, losses = 1 } },
                new { key = "b".PadLeft(32, '0'), pilotId = 7_000_002u, name = "Clear", mix = new { wins = 5, losses = 2 } },
            },
        });
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        http.Request.ContentLength = body.Length;
        ctl.ControllerContext = new ControllerContext { HttpContext = http };

        var result = await ctl.Submit(CancellationToken.None);
        var obj = Assert.IsType<ObjectResult>(result);
        Assert.Equal(200, obj.StatusCode);
        var submitted = Assert.IsType<LeaderboardSubmitResult>(obj.Value);
        Assert.True(submitted.Ok);
        Assert.Equal(1, submitted.Accepted);
        Assert.True(submitted.Rejected >= 1);
        var names = store.Board("mix").Rows.Select(r => r.Name).ToList();
        Assert.DoesNotContain("Banned", names);
        Assert.Contains("Clear", names);
    }

    private static ModerationNoticeController.ClearBody Check(ModerationGate gate, string ip, string? accessCode, uint pilotId)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        var ctl = new ModerationNoticeController(gate) { ControllerContext = new ControllerContext { HttpContext = http } };
        var action = ctl.Check(new ModerationNoticeController.CheckBody { AccessCode = accessCode, PilotId = pilotId });
        return Assert.IsType<ModerationNoticeController.ClearBody>(action.Value);
    }

    private sealed class FixedHttp : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        private readonly List<string> _lines;
        public ListLogger(List<string> lines) => _lines = lines;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _lines.Add(formatter(state, exception));
    }
}
