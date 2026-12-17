using Google.Protobuf;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using nue.protocol.exvs;
using ServerInfinite.CardEngine;
using ServerInfinite.Common;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Config;
using ServerInfinite.Persistence;
using Xunit;
using CrGame = Exvs2.CardServer.Protocol.Game;

namespace Server.Tests;

/// <summary>CardEngine (docs/CARD-ENGINE.md): Legacy stays the default, CleanRoom answers the cab through our own card
/// server, the first CleanRoom start imports the legacy cards, and the startup line names this server only.</summary>
public sealed class CleanRoomCardEngineTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "card-engine-" + Guid.NewGuid().ToString("n"));

    public CleanRoomCardEngineTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private CleanRoomCardServer Engine(bool import = true, Action<CardServerConfig>? tweak = null)
    {
        var cfg = new CardServerConfig();
        cfg.CardEngine.Mode = CardEngineConfigurations.CleanRoom;
        cfg.CardEngine.ImportOnFirstRun = import;
        tweak?.Invoke(cfg);
        return new CleanRoomCardServer(cfg, NullLoggerFactory.Instance, _dir, null);
    }

    [Fact]
    public void Legacy_Is_The_Default_And_Opens_Nothing()
    {
        var cfg = new CardServerConfig();
        Assert.Equal(CardEngineConfigurations.Legacy, cfg.CardEngine.Mode);
        Assert.False(cfg.CardEngine.IsCleanRoom);
        var engine = new CleanRoomCardServer(cfg, NullLoggerFactory.Instance, _dir, null);
        Assert.False(engine.Enabled);
        Assert.Null(engine.Cards);
        Assert.False(Directory.Exists(Path.Combine(_dir, "CardData")));
    }

    [Theory]
    [InlineData("CleanRoom", true)]
    [InlineData("cleanroom", true)]
    [InlineData(" clean-room ", true)]
    [InlineData("Legacy", false)]
    [InlineData("", false)]
    [InlineData("something-else", false)]
    public void Mode_Is_Read_Leniently_And_Unknown_Means_Legacy(string mode, bool clean)
    {
        Assert.Equal(clean, new CardEngineConfigurations { Mode = mode }.IsCleanRoom);
    }

    [Fact]
    public void Startup_Line_Is_Name_And_Version_Only()
    {
        Assert.Equal("EXVS2 Server 0.7.4+abc1234", StartupBanner.Line("0.7.4+abc1234"));
        Assert.StartsWith("EXVS2 Server ", StartupBanner.Line());
        var program = File.ReadAllText(Path.Combine(RepoRoot(), "Server-Infinite", "Program.cs"));
        Assert.DoesNotContain("LAZYSHEEP", program, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SERVER-INFINITE FOR", program, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Wire_Types_Round_Trip_Including_Fields_One_Side_Does_Not_Know()
    {
        var req = new Request
        {
            Type = MethodType.MthdPreLoadCard, RequestId = "r-1", PcbSerial = "PCB-TEST",
            pre_load_card = new Request.PreLoadCard { IsCard = true, AccessCode = "00000000000000000001", ChipId = "chip-1" },
        };
        var parsed = CrGame.Request.Parser.ParseFrom(CleanRoomCardServer.Encode(req));
        Assert.Equal(CrGame.MethodType.MthdPreLoadCard, parsed.Type);
        Assert.Equal("r-1", parsed.RequestId);
        Assert.Equal("PCB-TEST", parsed.PcbSerial);
        Assert.Equal("00000000000000000001", parsed.PreLoadCard.AccessCode);
        Assert.Equal("chip-1", parsed.PreLoadCard.ChipId);

        // a field number neither schema uses survives the trip back (the generated types keep unknown fields)
        var resp = new CrGame.Response { Type = CrGame.MethodType.MthdPing, RequestId = "r-2", Error = CrGame.Error.Success };
        var bytes = resp.ToByteArray().Concat(new byte[] { 0xF8, 0xFF, 0x3F, 0x07 }).ToArray();   // field 131071, varint 7
        var back = CleanRoomCardServer.Decode(bytes);
        Assert.Equal(MethodType.MthdPing, back.Type);
        Assert.Equal("r-2", back.RequestId);
        using var ms = new MemoryStream();
        ProtoBuf.Serializer.Serialize(ms, back);
        Assert.EndsWith(Convert.ToHexString(new byte[] { 0xF8, 0xFF, 0x3F, 0x07 }), Convert.ToHexString(ms.ToArray()));
    }

    [Fact]
    public async Task A_New_Card_Registers_And_Loads_Through_The_Clean_Room_Card_Server()
    {
        var engine = Engine(import: false);
        var pcb = await engine.HandleAsync(new Request
        {
            Type = MethodType.MthdRegisterPcb, RequestId = "1", PcbSerial = "PCB-TEST",
            register_pcb = new Request.RegisterPcb { PcbType = PcbType.PcbCabinet, LocName = "Test", LocNick = "T", Addr0 = "127.0.0.1" },
        }, System.Net.IPAddress.Loopback, "127.0.0.1:28080", default);
        Assert.Equal(Error.Success, pcb.Error);

        const string access = "00000000000000000042";
        var pre = await engine.HandleAsync(PreLoad(access), System.Net.IPAddress.Loopback, "127.0.0.1:28080", default);
        Assert.Equal(MethodType.MthdPreLoadCard, pre.Type);
        Assert.Equal("2", pre.RequestId);

        var reg = await engine.HandleAsync(new Request
        {
            Type = MethodType.MthdRegisterCard, RequestId = "3", PcbSerial = "PCB-TEST",
            register_card = new Request.RegisterCard { IsCard = true, AccessCode = access, ChipId = "chip-42" },
        }, System.Net.IPAddress.Loopback, "127.0.0.1:28080", default);
        Assert.Equal(Error.Success, reg.Error);

        var again = await engine.HandleAsync(PreLoad(access), System.Net.IPAddress.Loopback, "127.0.0.1:28080", default);
        Assert.Equal(Error.Success, again.Error);
        var pilot = again.pre_load_card?.load_player?.PilotId ?? 0;
        Assert.NotEqual(0u, pilot);
        Assert.NotNull(engine.Cards!.FindByPilot(pilot));
        Assert.Equal(1, engine.Cards.CardCount());
        Assert.True(File.Exists(Path.Combine(_dir, "CardData", "cardserver.db")));
    }

    [Fact]
    public async Task A_Broken_Request_Gets_An_Error_Reply_Not_An_Exception()
    {
        var engine = Engine(import: false);
        var resp = await engine.HandleAsync(new Request { Type = (MethodType)9999, RequestId = "x", PcbSerial = "PCB-TEST" },
            null, null, default);
        Assert.Equal("x", resp.RequestId);
        Assert.NotEqual(Error.Success, resp.Error);
    }

    [Fact]
    public void First_Start_Imports_Legacy_Cards_With_Their_Pilot_Ids_And_Leaves_The_Old_Database_Alone()
    {
        var legacy = Path.Combine(_dir, "ServerInfinite.db");
        int legacyId;
        using (var db = new ServerDbContext(new DbContextOptionsBuilder<ServerDbContext>()
                   .UseSqlite(new SqliteConnectionStringBuilder { DataSource = legacy, Pooling = false }.ToString()).Options))
        {
            db.Database.Migrate();
            var card = new CardProfile
            {
                UserName = "Imported", AccessCode = "00000000000000000077", ChipId = "chip-77", SessionId = "sess-77",
                IsNewCard = false, DistinctTeamFormationToken = Guid.NewGuid().ToString("n")[..16],
            };
            db.CardProfiles.Add(card);
            db.SaveChangesAsync().GetAwaiter().GetResult();
            legacyId = card.Id;
        }
        SqliteConnection.ClearAllPools();
        var before = File.ReadAllBytes(legacy);

        var engine = Engine();
        engine.Start();
        var report = engine.FirstRunImport;
        Assert.NotNull(report);
        Assert.Equal(1, report!.Imported);
        var expected = report.SourceServerId > 0 ? (uint)(report.SourceServerId * 1_000_000L + legacyId) : (uint)legacyId;
        var imported = engine.Cards!.FindByPilot(expected);
        Assert.NotNull(imported);
        Assert.Equal("Imported", imported!.Name);
        Assert.Equal(before, File.ReadAllBytes(legacy));
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "CardData"), "legacy-import-*"));

        // a second start with cards present does not import again
        var second = Engine();
        second.Start();
        Assert.Null(second.FirstRunImport);
        Assert.Equal(1, second.Cards!.CardCount());
    }

    [Fact]
    public void Matchmaking_Addresses_Come_From_This_Server_When_The_Card_Server_File_Leaves_Them_Empty()
    {
        var engine = Engine(import: false, cfg =>
        {
            cfg.OnlineMatching.Enabled = true;
            cfg.OnlineMatching.MatchUrl = "http://mm.example.test:28080/match";
            cfg.OnlineMatching.StunHost = "stun.example.test";
        });
        var lc = engine.BuildConfig();
        Assert.Equal("http://mm.example.test:28080/match", lc.Config.Matchmaking.MatchUrl);
        Assert.Equal("http://mm.example.test:28080/tag", lc.Config.Matchmaking.TagUrl);
        Assert.Equal("stun.example.test", lc.Config.Matchmaking.StunHost);
        Assert.Equal(Path.Combine(_dir, "CardData"), lc.DataDir);

        Assert.Equal("http://x.test/tag", CleanRoomCardServer.TagUrlFrom("http://x.test/tag", "http://y.test/match"));
        Assert.Equal("", CleanRoomCardServer.TagUrlFrom("", "http://y.test/other"));
        Assert.Equal("10.0.0.1", CleanRoomCardServer.HostOnly("10.0.0.1:28080"));
        Assert.Equal("::1", CleanRoomCardServer.HostOnly("[::1]:28080"));
        Assert.Equal("mm.test", CleanRoomCardServer.HostOnly("mm.test"));
    }

    [Fact]
    public void Without_A_MatchUrl_A_Cab_Gets_This_Server_At_The_Address_It_Used()
    {
        var engine = Engine(import: false, cfg => cfg.OnlineMatching.Enabled = true);
        var raw = engine.BuildConfig().Config.Matchmaking;
        Assert.Equal("", raw.MatchUrl);
        // no request in flight: unchanged
        Assert.Same(raw, engine.FillFromCabHost(raw));
    }

    private static Request PreLoad(string access) => new()
    {
        Type = MethodType.MthdPreLoadCard, RequestId = "2", PcbSerial = "PCB-TEST",
        pre_load_card = new Request.PreLoadCard { IsCard = true, AccessCode = access, ChipId = "chip-42" },
    };

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Server-Infinite", "Program.cs"))) d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("repository root");
    }
}
