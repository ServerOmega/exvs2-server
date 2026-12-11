using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ServerInfinite.Common.Friends;
using ServerInfinite.Handlers.Game;
using ServerInfinite.HubPass;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Cards;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using ServerInfinite.Persistence;
using Xunit;

namespace Server.Tests;

// Opt-in auto-approval of Friend IDs this gateway's own card database issued (fake data only).
public sealed partial class SharedFriendsTests
{
    private const int GatewayServerId = 2012;

    public enum Row { Issued, Imported, Pending, OtherServer }

    private sealed class Cards(SqliteConnection connection)
    {
        public SqliteConnection Connection { get; } = connection;
        public uint Add(Row kind, DateTime? issuedUtc = null)
        {
            using var db = Open();
            var card = new CardProfile
            {
                AccessCode = "ac-" + Guid.NewGuid().ToString("N")[..8], ChipId = "chip-" + Guid.NewGuid().ToString("N")[..8],
                SessionId = "s", UserName = "PILOT", IsNewCard = kind == Row.Pending,
                DistinctTeamFormationToken = Guid.NewGuid().ToString("n")[..16],
            };
            if (kind is Row.Issued or Row.Pending or Row.OtherServer)
            {
                card.FriendIdIssuedUtc = issuedUtc ?? DateTime.UtcNow.AddMinutes(-10);
                card.FriendIdIssuedServerId = kind == Row.OtherServer ? 7 : GatewayServerId;
            }
            db.CardProfiles.Add(card);
            db.SaveChangesAsync().GetAwaiter().GetResult(); // the sync override trips on an unrelated entity
            return (uint)(GatewayServerId * PilotId.Block + card.Id);
        }
        public ServerDbContext Open() => new(new DbContextOptionsBuilder<ServerDbContext>().UseSqlite(Connection).Options);
    }

    private Cards NewCards()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        _cardDbs.Add(connection);
        var cards = new Cards(connection);
        using (var db = cards.Open()) db.Database.Migrate();
        PilotId.SetServerId(GatewayServerId);
        return cards;
    }

    private async Task<(Node Authority, Node Gateway, string Key, CardServerConfig Cfg)> AutoGateway(string name, Cards cards, bool auto = true)
    {
        var (authority, remote) = await EnrollmentAuthority();
        var cfg = EnrollmentGatewayConfig(name, authority, remote);
        cfg.Friends.Shared.Enrollment.AutoApproveIssuedIdentities = auto;
        Assert.True(SharedFriends.Valid(cfg));
        var gateway = await Start(cfg, cards: cards.Connection);
        return (authority, gateway, Key(gateway.Keys, "client").Key!, cfg);
    }

    private static string Pass(ECDsa card) => HubPassCrypto.PassId(card.ExportSubjectPublicKeyInfo());

    private static async Task<string> Refused(Node gateway, string key, ECDsa card, uint pilot)
    {
        var path = "/tag/friends/" + pilot;
        return await Error(await Send(gateway, key, path, Sign(card, pilot, path), false), HttpStatusCode.Forbidden);
    }

    private static JsonElement State(Node authority)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(authority.Cfg.Friends.Shared.StateFile));
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task GatewayIssuedIdentityEnrollsWithoutAManualApprovalAndTheAttestationCarriesTheAutoReason()
    {
        var cards = NewCards();
        var (authority, gateway, key, _) = await AutoGateway("auto-on", cards);
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pilot = cards.Add(Row.Issued);
        Assert.True(gateway.Keys.Bind(pilot, Pass(card)));
        var path = "/tag/friends/" + pilot;
        await Ok(await Send(gateway, key, path, Sign(card, pilot, path), false));
        var state = State(authority);
        Assert.Equal(Pass(card), state.GetProperty("identities").GetProperty(pilot.ToString()).GetString());
        var enrollment = state.GetProperty("enrollments").GetProperty(pilot.ToString());
        var bound = gateway.Keys.BindingRecordOf(pilot)!.Value.BoundUtc;
        var expected = PilotProof.BodyHash(JsonSerializer.SerializeToUtf8Bytes(
            new FriendEligibilityApproval(pilot, Pass(card), new DateTimeOffset(DateTime.SpecifyKind(bound, DateTimeKind.Utc)),
                FriendEnrollment.AutoReason, false), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Equal("auto: gateway-issued", FriendEnrollment.AutoReason);
        Assert.Equal(expected, enrollment.GetProperty("approvalHash").GetString());
        // A manual approval for the same binding carries a different hash (its own reason is hashed in).
        var manual = PilotProof.BodyHash(JsonSerializer.SerializeToUtf8Bytes(
            new FriendEligibilityApproval(pilot, Pass(card), new DateTimeOffset(DateTime.SpecifyKind(bound, DateTimeKind.Utc)),
                "Operator review.", false), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.NotEqual(manual, enrollment.GetProperty("approvalHash").GetString());
    }

    [Fact]
    public async Task SettingOffMeansNoAutoApprovalEvenForAGatewayIssuedIdentity()
    {
        var cards = NewCards();
        var (authority, gateway, key, cfg) = await AutoGateway("auto-off", cards, auto: false);
        Assert.False(new FriendEnrollmentConfigurations().AutoApproveIssuedIdentities);
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pilot = cards.Add(Row.Issued);
        Assert.True(gateway.Keys.Bind(pilot, Pass(card)));
        Assert.Equal("friends-identity-unseeded", await Refused(gateway, key, card, pilot));
        Assert.False(File.Exists(authority.Cfg.Friends.Shared.StateFile));
        Assert.False(File.Exists(cfg.Friends.Shared.Enrollment.EligibilityFile));
    }

    [Theory]
    [InlineData(Row.Imported)]
    [InlineData(Row.Pending)]
    [InlineData(Row.OtherServer)]
    public async Task ImportedPendingOrOtherServerRowsAreNeverAutoEligible(Row kind)
    {
        var cards = NewCards();
        var (authority, gateway, key, _) = await AutoGateway("auto-" + kind, cards);
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pilot = cards.Add(kind);
        Assert.True(gateway.Keys.Bind(pilot, Pass(card)));
        Assert.Equal("friends-identity-unseeded", await Refused(gateway, key, card, pilot));
        Assert.False(File.Exists(authority.Cfg.Friends.Shared.StateFile));
    }

    [Fact]
    public async Task AFriendIdWithNoLocalCardRowOrAnotherServersPrefixIsNeverAutoEligible()
    {
        var cards = NewCards();
        var (authority, gateway, key, _) = await AutoGateway("auto-no-row", cards);
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        uint missing = GatewayServerId * (uint)PilotId.Block + 987_654;
        uint foreign = 7u * (uint)PilotId.Block + (cards.Add(Row.Issued) % (uint)PilotId.Block);
        Assert.True(gateway.Keys.Bind(missing, Pass(card)));
        Assert.Equal("friends-identity-unseeded", await Refused(gateway, key, card, missing));
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.True(gateway.Keys.Bind(foreign, Pass(other)));
        Assert.Equal("friends-identity-unseeded", await Refused(gateway, key, other, foreign));
        Assert.False(File.Exists(authority.Cfg.Friends.Shared.StateFile));
    }

    [Fact]
    public async Task ABindingMadeBeforeTheIdWasIssuedIsNotProvenance()
    {
        var cards = NewCards();
        var (authority, gateway, key, _) = await AutoGateway("auto-early-binding", cards);
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pilot = cards.Add(Row.Issued, DateTime.UtcNow.AddMinutes(10));
        Assert.True(gateway.Keys.Bind(pilot, Pass(card)));
        Assert.Equal("friends-identity-unseeded", await Refused(gateway, key, card, pilot));
        Assert.False(File.Exists(authority.Cfg.Friends.Shared.StateFile));
    }

    [Fact]
    public async Task AFirstProofForAnIssuedIdIsNotEnoughOnItsOwnRequest()
    {
        var cards = NewCards();
        var (authority, gateway, key, _) = await AutoGateway("auto-first-proof", cards);
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pilot = cards.Add(Row.Issued);
        // The request that creates the binding cannot be attested; a later request can.
        Assert.Equal("friends-identity-unseeded", await Refused(gateway, key, card, pilot));
        Assert.False(File.Exists(authority.Cfg.Friends.Shared.StateFile));
        var path = "/tag/friends/" + pilot;
        await Ok(await Send(gateway, key, path, Sign(card, pilot, path), false));
        Assert.Equal(Pass(card), State(authority).GetProperty("identities").GetProperty(pilot.ToString()).GetString());
    }

    [Fact]
    public async Task ADifferentCardWithTheSameFriendIdIsRefusedAndNeverEnrolled()
    {
        var cards = NewCards();
        var (authority, gateway, key, _) = await AutoGateway("auto-other-card", cards);
        using var owner = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pilot = cards.Add(Row.Issued);
        Assert.True(gateway.Keys.Bind(pilot, Pass(owner)));
        Assert.Equal("pilot-proof-mismatch", await Refused(gateway, key, other, pilot));
        Assert.False(File.Exists(authority.Cfg.Friends.Shared.StateFile));
        var path = "/tag/friends/" + pilot;
        await Ok(await Send(gateway, key, path, Sign(owner, pilot, path), false));
        Assert.Equal(Pass(owner), State(authority).GetProperty("identities").GetProperty(pilot.ToString()).GetString());
        Assert.Equal("pilot-proof-mismatch", await Refused(gateway, key, other, pilot));
    }

    [Fact]
    public async Task ARevokedLedgerEntryOverridesAutoApprovalWhetherItWasApprovedBeforeOrBlockedAhead()
    {
        var cards = NewCards();
        var (authority, gateway, key, cfg) = await AutoGateway("auto-revoked", cards);
        var file = cfg.Friends.Shared.Enrollment.EligibilityFile;
        using var one = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var two = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var approvedThenRevoked = cards.Add(Row.Issued);
        var blockedAhead = cards.Add(Row.Issued);
        Assert.True(gateway.Keys.Bind(approvedThenRevoked, Pass(one)));
        Assert.True(gateway.Keys.Bind(blockedAhead, Pass(two)));
        Assert.Equal(0, FriendsEligibilityCli.Run(new[] { "approve", file, approvedThenRevoked.ToString(), Pass(one), "Synthetic review." }, new StringWriter()));
        Assert.Equal(0, FriendsEligibilityCli.Run(new[] { "revoke", file, approvedThenRevoked.ToString() }, new StringWriter()));
        // Blocking an ID that was never approved by hand needs the card, so the entry has the usual shape.
        Assert.Equal(1, FriendsEligibilityCli.Run(new[] { "revoke", file, blockedAhead.ToString() }, new StringWriter()));
        Assert.Equal(0, FriendsEligibilityCli.Run(new[] { "revoke", file, blockedAhead.ToString(), Pass(two) }, new StringWriter()));
        Assert.Equal("friends-identity-unseeded", await Refused(gateway, key, one, approvedThenRevoked));
        Assert.Equal("friends-identity-unseeded", await Refused(gateway, key, two, blockedAhead));
        Assert.False(File.Exists(authority.Cfg.Friends.Shared.StateFile));
        var ledger = FriendEligibilityLedger.Read(file);
        Assert.All(ledger.Entries, e => Assert.True(e.Revoked));
        Assert.Equal(2, ledger.Entries.Count);
    }

    [Fact]
    public async Task AnyManualEntryForTheFriendIdOrCardBlocksAutoApprovalAndAManualApprovalStillWorks()
    {
        var cards = NewCards();
        var (authority, gateway, key, cfg) = await AutoGateway("auto-manual", cards);
        var file = cfg.Friends.Shared.Enrollment.EligibilityFile;
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cardTwo = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var conflicted = cards.Add(Row.Issued);
        var manual = cards.Add(Row.Issued);
        Assert.True(gateway.Keys.Bind(conflicted, Pass(card)));
        Assert.True(gateway.Keys.Bind(manual, Pass(cardTwo)));
        // An approval of this Friend ID for some other card is a conflict, not a reason to auto-approve.
        Assert.Equal(0, FriendsEligibilityCli.Run(new[] { "approve", file, conflicted.ToString(), "bbbbbbbbbbbbbbbbbbbbbb", "Synthetic review." }, new StringWriter()));
        Assert.Equal("friends-identity-unseeded", await Refused(gateway, key, card, conflicted));
        Assert.False(File.Exists(authority.Cfg.Friends.Shared.StateFile));
        Assert.Equal(0, FriendsEligibilityCli.Run(new[] { "approve", file, manual.ToString(), Pass(cardTwo), "Synthetic review." }, new StringWriter()));
        var path = "/tag/friends/" + manual;
        await Ok(await Send(gateway, key, path, Sign(cardTwo, manual, path), false));
        var hash = State(authority).GetProperty("enrollments").GetProperty(manual.ToString()).GetProperty("approvalHash").GetString();
        var approval = FriendEligibilityLedger.Read(file).Entries.Single(e => e.PilotId == manual);
        Assert.Equal(PilotProof.BodyHash(JsonSerializer.SerializeToUtf8Bytes(approval, new JsonSerializerOptions(JsonSerializerDefaults.Web))), hash);
        Assert.NotEqual("auto: gateway-issued", approval.Reason);
    }

    [Fact]
    public async Task AutoApprovalWithoutACardServerIdNeverApplies()
    {
        var cards = NewCards();
        var (authority, gateway, key, _) = await AutoGateway("auto-no-server-id", cards);
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pilot = cards.Add(Row.Issued);
        Assert.True(gateway.Keys.Bind(pilot, Pass(card)));
        PilotId.SetServerId(0);
        Assert.Equal("friends-identity-unseeded", await Refused(gateway, key, card, pilot));
        Assert.False(File.Exists(authority.Cfg.Friends.Shared.StateFile));
    }

    [Fact]
    public void AutoApprovalIsOptionalGatewayOnlyAndOffByDefault()
    {
        var gateway = new CardServerConfig();
        gateway.Friends.Shared.Mode = "gateway";
        gateway.Friends.Shared.RequireSeededIdentities = true;
        Assert.False(gateway.Friends.Shared.Enrollment.AutoApproveIssuedIdentities);
        var authority = new CardServerConfig();
        authority.Friends.Shared.Mode = "authority";
        authority.Friends.Shared.RequireSeededIdentities = true;
        authority.Friends.Shared.Enrollment.Enabled = true;
        authority.Friends.Shared.Enrollment.Audience = "synthetic-friends-authority";
        authority.Friends.Shared.Enrollment.Gateways.Add(new() { KeyId = "k1", Secret = EnrollmentSecret });
        authority.Friends.Shared.GatewayKeyIds.Add("k1");
        Assert.True(FriendEnrollment.Valid(authority));
        authority.Friends.Shared.Enrollment.AutoApproveIssuedIdentities = true;
        Assert.False(FriendEnrollment.Valid(authority));
    }

    [Fact]
    public async Task OnlyTheNewCardPathRecordsProvenanceAndOnlyWithACardServerId()
    {
        var cards = NewCards();
        using var db = cards.Open();
        var handler = new PreLoadCardQueryHandler(NullLogger<PreLoadCardQueryHandler>.Instance, db);
        Task Create(string code) => handler.Handle(new PreLoadCardQuery(new nue.protocol.exvs.Request
        {
            pre_load_card = new nue.protocol.exvs.Request.PreLoadCard { IsCard = true, AccessCode = code, ChipId = "chip-" + code },
        }), CancellationToken.None);
        await Create("fresh-1");
        var created = db.CardProfiles.Single(c => c.AccessCode == "fresh-1");
        Assert.Equal(GatewayServerId, created.FriendIdIssuedServerId);
        Assert.InRange(created.FriendIdIssuedUtc!.Value, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));
        Assert.True(created.IsNewCard); // not eligible until registration finishes
        await Create("fresh-1"); // an existing card is never re-stamped
        Assert.Single(db.CardProfiles.Where(c => c.AccessCode == "fresh-1"));
        PilotId.SetServerId(0);
        await Create("fresh-2");
        var unprefixed = db.CardProfiles.Single(c => c.AccessCode == "fresh-2");
        Assert.Null(unprefixed.FriendIdIssuedUtc);
        Assert.Null(unprefixed.FriendIdIssuedServerId);
    }

    [Fact]
    public void RowsFromBeforeTheMigrationHaveNoProvenance()
    {
        var cards = NewCards();
        using var db = cards.Open();
        var old = cards.Add(Row.Imported);
        Assert.Null(db.CardProfiles.Single(c => c.Id == (int)(old % (uint)PilotId.Block)).FriendIdIssuedUtc);
    }
}
