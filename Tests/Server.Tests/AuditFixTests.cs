using System.Net;
using Exvs2.Master.Protocol;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using nue.protocol.exvs;
using nue.protocol.mms;
using ServerInfinite.Handlers.Game;
using ServerInfinite.Handlers.Match;
using ServerInfinite.Lobbies;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Config;
using ServerInfinite.Moderation;
using ServerInfinite.Persistence;
using Xunit;

namespace Server.Tests;

public class AuditFixTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("audit-fix-").FullName;
    private readonly SqliteConnection _dbConn;
    public AuditFixTests()
    {
        _dbConn = new SqliteConnection("DataSource=:memory:");
        _dbConn.Open();
        using var db = Open();
        db.Database.Migrate();
    }
    public void Dispose()
    {
        _dbConn.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private ServerDbContext Open() => new(new DbContextOptionsBuilder<ServerDbContext>().UseSqlite(_dbConn).Options);

    private BanLog NewLog() => BanLog.Load(Path.Combine(_dir, Guid.NewGuid().ToString("n") + ".json"), "srv1-aaaaaaaaaaaaaaaaaaaa");

    private sealed class Scopes(ServerDbContext db) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(db);
        private sealed class Scope(ServerDbContext db) : IServiceScope
        {
            public IServiceProvider ServiceProvider { get; } = new Provider(db);
            public void Dispose() { }
        }
        private sealed class Provider(ServerDbContext db) : IServiceProvider
        {
            public object? GetService(Type serviceType) => serviceType == typeof(ServerDbContext) ? db : null;
        }
    }

    [Fact]
    public async Task SoloEntry_WithEmptyGroups_IsRefusedWhenMyplayerIsBanned()
    {
        var log = NewLog();
        Assert.True(log.Add(BanLog.ScopeLocal, BanLog.KindCardBan, "77", "Griefing", null).Ok);
        var gate = new ModerationGate(log, new Scopes(Open()));
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.77");
        var handler = new EntryMatchingCommandHandler(
            new Matchmaker(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1) { StaleAfter = 1e6 },
            Options.Create(new CardServerConfig()),
            new FixedHttp { HttpContext = http },
            gate);
        var entry = new nue.protocol.mms.Request.EntryMatching
        {
            ApplyId = 1,
            Myclient = new nue.protocol.mms.Client { NodeId = 9, PcbSerial = "SIM9", LocId = "L9", PrefCode = 13, GlobalIpaddress = "" },
            MatchingTimeout = 150,
            Myplayer = new nue.protocol.mms.Player { BanapassportAmId = 77 },
            World = new nue.protocol.mms.World { MuchaGameId = "GIB1", Version = 1, WorldId = 20 },
        };
        var reply = await handler.Handle(new EntryMatchingCommand(new nue.protocol.mms.Request { Type = nue.protocol.mms.MethodType.EntryMatching, entry_matching = entry }), CancellationToken.None);
        Assert.Equal(ErrorCode.ErrMaintenance, reply.Code);
    }

    [Fact]
    public async Task BannedCheck_DropsTheSearchSoOthersAreNotMatchedWithIt()
    {
        var log = NewLog();
        Assert.True(log.Add(BanLog.ScopeLocal, BanLog.KindCardBan, "88", "Griefing", null).Ok);
        var mm = new Matchmaker(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1) { StaleAfter = 1e6, NoCpuPartner = true };
        var entry = Solo(21, 88);
        Assert.Equal(ErrorCode.Success, mm.Entry(entry, 0, "203.0.113.10"));
        var gate = new ModerationGate(log, new Scopes(Open()));
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
        var handler = new CheckMatchingCommandHandler(mm, new FixedHttp { HttpContext = http }, gate);
        var reply = await handler.Handle(new CheckMatchingCommand(new nue.protocol.mms.Request
        {
            Type = nue.protocol.mms.MethodType.CheckMatching,
            check_matching = new nue.protocol.mms.Request.CheckMatching { NodeId = 21 },
        }), CancellationToken.None);
        Assert.Equal(ErrorCode.ErrMaintenance, reply.Code);
        Assert.Empty(mm.AmIdsFor(21));
        mm.Entry(Solo(22, 89), 1, "203.0.113.11");
        Assert.Null(mm.Check(22, 2, "203.0.113.11").Room);
    }

    [Fact]
    public async Task IssueNodeId_IsRefusedForABannedAddress()
    {
        var log = NewLog();
        Assert.True(log.Add(BanLog.ScopeLocal, BanLog.KindIpBan, "203.0.113.44", "Shared cabinet", null).Ok);
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.44");
        var handler = new MatchIssueNodeIdCommandHandler(new FileNodeIdAllocator(Path.Combine(_dir, "nodes.json")),
            NullLogger<MatchIssueNodeIdCommandHandler>.Instance, http: new FixedHttp { HttpContext = http },
            moderation: new ModerationGate(log, new Scopes(Open())));
        var reply = await handler.Handle(new MatchIssueNodeIdCommand(new nue.protocol.mms.Request
        {
            Type = nue.protocol.mms.MethodType.IssueNodeId,
            issue_node_id = new nue.protocol.mms.Request.IssueNodeId { IssueCount = 2 },
        }), CancellationToken.None);
        Assert.Equal(ErrorCode.ErrMaintenance, reply.Code);
    }

    [Fact]
    public void BanCheck_ResolvesTheLocalAccessCodeFromAPilotId()
    {
        using var db = Open();
        var pre = new PreLoadCardQueryHandler(NullLogger<PreLoadCardQueryHandler>.Instance, db);
        pre.Handle(new PreLoadCardQuery(new nue.protocol.exvs.Request
        {
            pre_load_card = new nue.protocol.exvs.Request.PreLoadCard { IsCard = true, AccessCode = "TESTCARD99", ChipId = "chip-99" },
        }), CancellationToken.None).GetAwaiter().GetResult();
        var card = db.CardProfiles.Single(c => c.AccessCode == "TESTCARD99");
        var log = NewLog();
        Assert.True(log.Add(BanLog.ScopeLocal, BanLog.KindCardBan, "TESTCARD99", "Cheating", null).Ok);
        var gate = new ModerationGate(log, new Scopes(db));
        Assert.NotNull(gate.ForCheck("203.0.113.8", null, (uint)card.Id));
    }

    [Fact]
    public void DamagedBanFile_DoesNotStartEmpty()
    {
        var path = Path.Combine(_dir, "broken.json");
        File.WriteAllText(path, "{ not json");
        Assert.Throws<InvalidDataException>(() => BanLog.Load(path, "srv1-aaaaaaaaaaaaaaaaaaaa"));
    }

    [Fact]
    public void RateLimiter_DoesNotResetEveryBucketWhenFull()
    {
        var lim = new IpRateLimiter(60, 1) { MaxKeys = 2 };
        Assert.True(lim.TryAcquire("a", 0));
        Assert.False(lim.TryAcquire("a", 0.1));
        Assert.True(lim.TryAcquire("b", 1));
        Assert.False(lim.TryAcquire("b", 1.1));
        Assert.True(lim.TryAcquire("c", 2));
        Assert.False(lim.TryAcquire("b", 1.2));
        Assert.True(lim.Count <= 2);
    }

    [Fact]
    public async Task PreLoadCard_IssuesARandomSession_AndLoadCardRejectsAnotherPilot()
    {
        using var db = Open();
        var pre = new PreLoadCardQueryHandler(NullLogger<PreLoadCardQueryHandler>.Instance, db);
        var created = await pre.Handle(new PreLoadCardQuery(new nue.protocol.exvs.Request
        {
            pre_load_card = new nue.protocol.exvs.Request.PreLoadCard { IsCard = true, AccessCode = "SESSIONCARD01", ChipId = "chip-s1" },
        }), CancellationToken.None);
        var session = created.pre_load_card!.SessionId;
        Assert.False(session.StartsWith("SESSIONCARD01", StringComparison.Ordinal));
        Assert.Equal(48, session.Length);

        var card = db.CardProfiles.Single(c => c.AccessCode == "SESSIONCARD01");
        card.IsNewCard = false;
        db.SaveChanges();

        var loaded = await pre.Handle(new PreLoadCardQuery(new nue.protocol.exvs.Request
        {
            pre_load_card = new nue.protocol.exvs.Request.PreLoadCard { IsCard = true, AccessCode = "SESSIONCARD01", ChipId = "chip-s1" },
        }), CancellationToken.None);
        session = loaded.pre_load_card!.SessionId;
        var load = new LoadCardQueryHandler(NullLogger<LoadCardQueryHandler>.Instance, db);
        var bad = await load.Handle(new LoadCardQuery(new nue.protocol.exvs.Request
        {
            load_card = new nue.protocol.exvs.Request.LoadCard { SessionId = session, PilotId = 999999 },
        }), CancellationToken.None);
        Assert.Equal(Error.ErrServer, bad.Error);

        var good = await load.Handle(new LoadCardQuery(new nue.protocol.exvs.Request
        {
            load_card = new nue.protocol.exvs.Request.LoadCard { SessionId = session, PilotId = PilotId.Wire(card.Id) },
        }), CancellationToken.None);
        Assert.NotEqual(Error.ErrServer, good.Error);
    }

    [Fact]
    public async Task RegisterCard_RequiresASessionId()
    {
        using var db = Open();
        var pre = new PreLoadCardQueryHandler(NullLogger<PreLoadCardQueryHandler>.Instance, db);
        await pre.Handle(new PreLoadCardQuery(new nue.protocol.exvs.Request
        {
            pre_load_card = new nue.protocol.exvs.Request.PreLoadCard { IsCard = true, AccessCode = "SESSIONCARD02", ChipId = "chip-s2" },
        }), CancellationToken.None);
        var reg = new RegisterCardCommandHandler(NullLogger<RegisterCardCommandHandler>.Instance, db);
        var refused = await reg.Handle(new RegisterCardCommand(new nue.protocol.exvs.Request
        {
            register_card = new nue.protocol.exvs.Request.RegisterCard { IsCard = true, AccessCode = "SESSIONCARD02", ChipId = "chip-s2", SessionId = "" },
        }), CancellationToken.None);
        Assert.Equal(Error.ErrServer, refused.Error);
        Assert.True(db.CardProfiles.Single(c => c.AccessCode == "SESSIONCARD02").IsNewCard);
    }

    [Fact]
    public void BannedPilot_IsHiddenOnBoardReadAndDroppedFromTheStore()
    {
        var store = new LeaderboardStore { MinMatches = 1, MinSubmitInterval = TimeSpan.Zero };
        store.Submit(new LeaderboardSubmission
        {
            ServerId = 7, GeneratedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Full = true,
            Entries =
            {
                new LeaderboardEntryIn { Key = new string('a', 32), PilotId = 7_000_001, Name = "Banned", Mix = new LeaderboardStats { Wins = 6, Losses = 1 } },
                new LeaderboardEntryIn { Key = new string('b', 32), PilotId = 7_000_002, Name = "Clear", Mix = new LeaderboardStats { Wins = 5, Losses = 2 } },
            },
        });
        store.PilotBanned = pid => pid == 7_000_001;
        var page = store.Board("mix", 10, 1);
        Assert.DoesNotContain(page.Rows, r => r.Name == "Banned");
        Assert.Contains(page.Rows, r => r.Name == "Clear");
        Assert.Equal(1, store.DropPilot(7_000_001));
        store.PilotBanned = null;
        Assert.DoesNotContain(store.Board("mix", 10, 1).Rows, r => r.Name == "Banned");
    }

    [Fact]
    public void MasterHttp_IsRejectedUnlessAllowedOrLoopback()
    {
        Assert.False(ServerInfinite.MasterList.MasterPublisher.TryMasterUri("http://master.example:28200", allowHttp: false, out _));
        Assert.True(ServerInfinite.MasterList.MasterPublisher.TryMasterUri("https://master.example:28200", allowHttp: false, out _));
        Assert.True(ServerInfinite.MasterList.MasterPublisher.TryMasterUri("http://127.0.0.1:28200", allowHttp: false, out _));
        Assert.True(ServerInfinite.MasterList.MasterPublisher.TryMasterUri("http://master.example:28200", allowHttp: true, out _));
    }

    private static nue.protocol.mms.Request.EntryMatching Solo(uint node, uint am)
    {
        var c = new nue.protocol.mms.Client
        {
            NodeId = node, PcbSerial = "P" + node, LocId = "L" + node, PrefCode = 13,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent,
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        var e = new nue.protocol.mms.Request.EntryMatching
        {
            ApplyId = 1, Myclient = c, MatchingTimeout = 150, Myplayer = new nue.protocol.mms.Player { BanapassportAmId = am },
            World = new nue.protocol.mms.World { MuchaGameId = "GIB1", Version = 1, WorldId = 20 },
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        return e;
    }

    private sealed class FixedHttp : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }
}
