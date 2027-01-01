using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using nue.protocol.exvs;
using ServerInfinite.Handlers.Game;
using ServerInfinite.Handlers.Upload;
using ServerInfinite.Lobbies;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Config;
using ServerInfinite.Persistence;
using Xunit;

namespace Server.Tests;

public class SecurityHardeningTests : IDisposable
{
    private readonly SqliteConnection _dbConn;
    public SecurityHardeningTests()
    {
        _dbConn = new SqliteConnection("DataSource=:memory:");
        _dbConn.Open();
        using var db = Open();
        db.Database.Migrate();
    }
    public void Dispose() => _dbConn.Dispose();
    private ServerDbContext Open() => new(new DbContextOptionsBuilder<ServerDbContext>().UseSqlite(_dbConn).Options);

    [Fact]
    public void SqliteVersion_IsAtLeast_3_51_2()
    {
        SQLitePCL.Batteries_V2.Init();
        using var cmd = _dbConn.CreateCommand();
        cmd.CommandText = "select sqlite_version()";
        var version = (string)cmd.ExecuteScalar()!;
        var parts = version.Split('.').Select(int.Parse).ToArray();
        Assert.True(parts[0] > 3 || (parts[0] == 3 && (parts[1] > 51 || (parts[1] == 51 && parts[2] >= 2))), version);
    }

    [Fact]
    public void ShippedDefaults_KeepPublicMatchmakerOptIn_AndMixRelayOff()
    {
        var shipped = Path.Combine(ServerJsonStoreTests.RepoRoot(), "Server-Infinite", "Configurations", "server.json");
        var text = File.ReadAllText(shipped);
        Assert.Contains("\"TagAccess\": \"legacy-only\"", text);
        Assert.DoesNotContain("\"TagAccess\": \"open\"", text);
        Assert.Contains("\"ShuffleNextSearchMerge\": false", text);
        Assert.Contains("\"ShuffleInSessionRecall\": false", text);
        Assert.DoesNotContain("\"ForwardData\": true", text);
        Assert.False(new RelayConfigurations().ForwardData);
        Assert.False(new RelayConfigurations().SideChannelKey);
        Assert.False(new OnlineMatchingConfigurations().ShuffleNextSearchMerge);
        Assert.False(new OnlineMatchingConfigurations().ShuffleInSessionRecall);
        Assert.Equal("bind", new OnlineTagConfigurations().PilotProof);
        Assert.Equal("legacy-only", new OnlineTagConfigurations().TagAccess);
        Assert.False(new GameFoldersConfigurations().AllowBrowse);
    }

    [Fact]
    public async Task PreLoadCard_RejectsBadIdentity_AndLoadCardPilotZeroUsesTheSession()
    {
        using var db = Open();
        var pre = new PreLoadCardQueryHandler(NullLogger<PreLoadCardQueryHandler>.Instance, db);
        var bad = await pre.Handle(new PreLoadCardQuery(new Request
        {
            pre_load_card = new Request.PreLoadCard { IsCard = true, AccessCode = "bad code!", ChipId = "chip" },
        }), CancellationToken.None);
        Assert.Equal(Error.ErrServer, bad.Error);

        var created = await pre.Handle(new PreLoadCardQuery(new Request
        {
            pre_load_card = new Request.PreLoadCard { IsCard = true, AccessCode = "HARDENCARD01", ChipId = "chip-h1" },
        }), CancellationToken.None);
        var card = db.CardProfiles.Single(c => c.AccessCode == "HARDENCARD01");
        card.IsNewCard = false;
        db.SaveChanges();
        var loaded = await pre.Handle(new PreLoadCardQuery(new Request
        {
            pre_load_card = new Request.PreLoadCard { IsCard = true, AccessCode = "HARDENCARD01", ChipId = "chip-h1" },
        }), CancellationToken.None);
        var load = new LoadCardQueryHandler(NullLogger<LoadCardQueryHandler>.Instance, db);
        var zero = await load.Handle(new LoadCardQuery(new Request
        {
            load_card = new Request.LoadCard { SessionId = loaded.pre_load_card!.SessionId, PilotId = 0 },
        }), CancellationToken.None);
        Assert.NotEqual(Error.ErrServer, zero.Error);
        Assert.NotNull(zero.load_card);

        var wrong = await load.Handle(new LoadCardQuery(new Request
        {
            load_card = new Request.LoadCard { SessionId = loaded.pre_load_card!.SessionId, PilotId = 999999 },
        }), CancellationToken.None);
        Assert.Equal(Error.ErrServer, wrong.Error);

        var missing = await load.Handle(new LoadCardQuery(new Request
        {
            load_card = new Request.LoadCard { SessionId = "no-such-session", PilotId = 0 },
        }), CancellationToken.None);
        Assert.Equal(Error.ErrServer, missing.Error);
    }

    [Fact]
    public async Task RegisterOption_RequiresTheCabinetThatLoadedTheCard()
    {
        using var db = Open();
        var play = new CardPlayBind();
        var pre = new PreLoadCardQueryHandler(NullLogger<PreLoadCardQueryHandler>.Instance, db, play: play);
        await pre.Handle(new PreLoadCardQuery(new Request
        {
            PcbSerial = "PCB-A",
            pre_load_card = new Request.PreLoadCard { IsCard = true, AccessCode = "HARDENCARD02", ChipId = "chip-h2" },
        }), CancellationToken.None);
        var card = db.CardProfiles.Single(c => c.AccessCode == "HARDENCARD02");
        card.IsNewCard = false;
        db.SaveChanges();
        var again = await pre.Handle(new PreLoadCardQuery(new Request
        {
            PcbSerial = "PCB-A",
            pre_load_card = new Request.PreLoadCard { IsCard = true, AccessCode = "HARDENCARD02", ChipId = "chip-h2" },
        }), CancellationToken.None);
        var load = new LoadCardQueryHandler(NullLogger<LoadCardQueryHandler>.Instance, db, play: play);
        await load.Handle(new LoadCardQuery(new Request
        {
            PcbSerial = "PCB-A",
            load_card = new Request.LoadCard { SessionId = again.pre_load_card!.SessionId, PilotId = ServerInfinite.Matchmaking.PilotId.Wire(card.Id) },
        }), CancellationToken.None);

        var friends = new FakeFriends();
        var handler = new RegisterOptionCommandHandler(NullLogger<RegisterOptionCommandHandler>.Instance, db, friends, new FriendOutbox(), play);
        var refused = await handler.Handle(new RegisterOptionCommand(new Request
        {
            PcbSerial = "PCB-B",
            register_option = new Request.RegisterOption { MobileUserId = ServerInfinite.Matchmaking.PilotId.Wire(card.Id), FriendPilotId = 9 },
        }), CancellationToken.None);
        Assert.Equal(Error.ErrServer, refused.Error);

        var ok = await handler.Handle(new RegisterOptionCommand(new Request
        {
            PcbSerial = "PCB-A",
            register_option = new Request.RegisterOption { MobileUserId = ServerInfinite.Matchmaking.PilotId.Wire(card.Id), FriendPilotId = 9 },
        }), CancellationToken.None);
        Assert.Equal(Error.Success, ok.Error);
    }

    [Fact]
    public void ReplayUpload_RequiresATicketFromTheSameCabinet()
    {
        var gate = new ReplayUploadGate();
        Assert.False(gate.Allow("0", "123", "203.0.113.8"));
        gate.Issue("0", "123", "203.0.113.8");
        Assert.True(gate.Allow("0", "123", "203.0.113.8"));
        Assert.False(gate.Allow("0", "123", "203.0.113.9"));
    }

    [Fact]
    public void CardIdentity_AcceptsArcadeCodes()
    {
        Assert.True(CardIdentity.Ok("TESTCARD99"));
        Assert.True(CardIdentity.Ok("chip-99"));
        Assert.False(CardIdentity.Ok(""));
        Assert.False(CardIdentity.Ok(new string('a', 33)));
        Assert.False(CardIdentity.Ok("no spaces"));
    }

    private sealed class FakeFriends : ServerInfinite.Matchmaking.IFriendClient
    {
        public Task<ServerInfinite.Matchmaking.FriendOutcome> RequestAsync(uint from, string fromName, uint to, string source, CancellationToken ct = default) =>
            Task.FromResult(new ServerInfinite.Matchmaking.FriendOutcome { PilotId = to, Result = ServerInfinite.Matchmaking.FriendResult.Sent });

        public Task<IReadOnlyList<ServerInfinite.Matchmaking.FriendOutcome>> AcceptAsync(uint by, string byName, IReadOnlyList<uint> others, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ServerInfinite.Matchmaking.FriendOutcome>>(Array.Empty<ServerInfinite.Matchmaking.FriendOutcome>());
        public Task<IReadOnlyList<ServerInfinite.Matchmaking.FriendOutcome>> DeclineAsync(uint by, IReadOnlyList<uint> others, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ServerInfinite.Matchmaking.FriendOutcome>>(Array.Empty<ServerInfinite.Matchmaking.FriendOutcome>());
        public Task<IReadOnlyList<ServerInfinite.Matchmaking.FriendOutcome>> RemoveAsync(uint by, IReadOnlyList<uint> others, bool deleteTagTeams, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ServerInfinite.Matchmaking.FriendOutcome>>(Array.Empty<ServerInfinite.Matchmaking.FriendOutcome>());
        public Task<IReadOnlyList<ServerInfinite.Matchmaking.FriendOutcome>> BlockAsync(uint by, IReadOnlyList<uint> targets, string source, bool deleteTagTeams, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ServerInfinite.Matchmaking.FriendOutcome>>(Array.Empty<ServerInfinite.Matchmaking.FriendOutcome>());
        public Task<IReadOnlyList<ServerInfinite.Matchmaking.FriendOutcome>> UnblockAsync(uint by, IReadOnlyList<uint> targets, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ServerInfinite.Matchmaking.FriendOutcome>>(Array.Empty<ServerInfinite.Matchmaking.FriendOutcome>());
        public Task<ServerInfinite.Matchmaking.FriendPage> ListAsync(uint pilot, ServerInfinite.Matchmaking.FriendQuery query, CancellationToken ct = default) =>
            Task.FromResult(new ServerInfinite.Matchmaking.FriendPage());

        public Task<IReadOnlyList<uint>> BlockedIdsAsync(uint pilot, int max, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<uint>>(Array.Empty<uint>());
        public Task<IReadOnlyList<uint>> PlayedAsync(uint self, IReadOnlyList<uint> others, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<uint>>(Array.Empty<uint>());
    }
}
