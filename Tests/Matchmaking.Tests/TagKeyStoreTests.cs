using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [2026-11-22 tag keys] per-card-server keys, invite codes and pilot claims (docs/TAG-KEYS.md)
public class TagKeyStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tagkeys-" + Guid.NewGuid().ToString("N"));
    private DateTime _now = new(2026, 11, 22, 20, 0, 0, DateTimeKind.Utc);
    private double _sec = 1000;

    private string File_ => Path.Combine(_dir, "tag_keys.json");

    private TagKeyStore New(string? path = null) => new(path ?? File_) { UtcNow = () => _now, Seconds = () => _sec };

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void ModeParsesAndDefaultsToLegacyOnly()
    {
        Assert.Equal(TagAccessMode.LegacyOnly, TagAccess.Parse(null));
        Assert.Equal(TagAccessMode.LegacyOnly, TagAccess.Parse(""));
        Assert.Equal(TagAccessMode.LegacyOnly, TagAccess.Parse("typo"));
        Assert.Equal(TagAccessMode.Open, TagAccess.Parse(" Open "));
        Assert.Equal(TagAccessMode.Invite, TagAccess.Parse("invite-only"));
        Assert.Equal(TagAccessMode.Invite, TagAccess.Parse("INVITE"));
        Assert.Equal("legacy-only", new ServerInfinite.Models.Config.OnlineTagConfigurations().TagAccess);
    }

    [Fact]
    public void OpenRegistrationGivesAKeyThatValidatesAndOnlyItsHashIsStored()
    {
        var s = New();
        var r = s.Register(TagAccessMode.Open, 0, "Shop A", null);
        Assert.Equal(TagRegisterStatus.Ok, r.Status);
        Assert.StartsWith(TagKeyStore.KeyPrefix, r.Key);
        var rec = s.Validate(r.Key);
        Assert.NotNull(rec);
        Assert.Equal("Shop A", rec!.Label);
        Assert.Equal("", rec.Hash);   // records handed out never carry the hash
        var json = File.ReadAllText(File_);
        Assert.DoesNotContain(r.Key!, json);
        Assert.Contains(TagKeyStore.Sha256Hex(r.Key!), json);
        Assert.Null(s.Validate(r.Key + "x"));
        Assert.Null(s.Validate("tk1." + rec.Id + ".wrong"));
        Assert.Null(s.Validate("not-a-key"));
        Assert.Null(s.Validate(null));
    }

    [Fact]
    public void LegacyOnlyRefusesRegistration()
    {
        var r = New().Register(TagAccessMode.LegacyOnly, 0, "Shop", null);
        Assert.Equal(TagRegisterStatus.Closed, r.Status);
        Assert.Equal("registration-closed", r.Error);
        Assert.Null(r.Key);
    }

    [Fact]
    public void BadRequestsAreRefused()
    {
        var s = New();
        Assert.Equal(TagRegisterStatus.BadRequest, s.Register(TagAccessMode.Open, 0, "  ", null).Status);
        Assert.Equal(TagRegisterStatus.BadRequest, s.Register(TagAccessMode.Open, -1, "x", null).Status);
        Assert.Equal(TagRegisterStatus.BadRequest, s.Register(TagAccessMode.Open, 4001, "x", null).Status);
        Assert.Equal(TagKeyStore.MaxLabelLength, TagKeyStore.CleanLabel(new string('a', 200)).Length);
        Assert.Equal("ab", TagKeyStore.CleanLabel("a\u0000\nb"));
    }

    [Fact]
    public void InviteModeNeedsAValidCodeAndCountsUses()
    {
        var s = New();
        Assert.Equal(TagRegisterStatus.InviteRequired, s.Register(TagAccessMode.Invite, 0, "A", null).Status);
        Assert.Equal(TagRegisterStatus.InviteInvalid, s.Register(TagAccessMode.Invite, 0, "A", "INV-AAAA-BBBB-CCCC").Status);
        var (inv, code) = s.CreateInvite(maxUses: 2, days: 1, note: "for Bob");
        Assert.StartsWith(TagKeyStore.InvitePrefix, code);
        Assert.DoesNotContain(code, File.ReadAllText(File_));
        Assert.Equal(TagRegisterStatus.Ok, s.Register(TagAccessMode.Invite, 0, "A", code.ToLowerInvariant().Replace("-", " ")).Status);
        var second = s.Register(TagAccessMode.Invite, 0, "B", code);
        Assert.Equal(TagRegisterStatus.Ok, second.Status);
        Assert.Equal(inv.Id, s.Keys().Last().InviteId);
        Assert.Equal(TagRegisterStatus.InviteInvalid, s.Register(TagAccessMode.Invite, 0, "C", code).Status);   // used up
        Assert.Equal(2, s.Invites().Single().Uses);
    }

    [Fact]
    public void InviteCodesExpireAndCanBeRevoked()
    {
        var s = New();
        var (_, code) = s.CreateInvite(0, days: 1);
        var (inv2, code2) = s.CreateInvite(0, days: 0);   // never expires
        _now = _now.AddDays(2);
        Assert.Equal(TagRegisterStatus.InviteInvalid, s.Register(TagAccessMode.Invite, 0, "A", code).Status);
        Assert.True(s.RevokeInvite(inv2.Id));
        Assert.Equal(TagRegisterStatus.InviteInvalid, s.Register(TagAccessMode.Invite, 0, "A", code2).Status);
        Assert.False(s.RevokeInvite("nope"));
    }

    [Fact]
    public void OpenModeIgnoresInviteCodes_AndTheSharedSecretSkipsTheInvite()
    {
        var s = New();
        Assert.Equal(TagRegisterStatus.Ok, s.Register(TagAccessMode.Open, 0, "A", "garbage").Status);
        var t = s.Register(TagAccessMode.Invite, 0, "Mine", null, presentedLegacy: true);
        Assert.Equal(TagRegisterStatus.Ok, t.Status);
        Assert.True(t.Record!.Trusted);
    }

    [Fact]
    public void ServerIdIsFirstComeAndRevokeKeepsItTakenUntilReset()
    {
        var s = New();
        var a = s.Register(TagAccessMode.Open, 42, "A", null);
        Assert.Equal(TagRegisterStatus.Ok, a.Status);
        var b = s.Register(TagAccessMode.Open, 42, "B", null);
        Assert.Equal(TagRegisterStatus.ServerIdTaken, b.Status);
        Assert.Equal(409, b.HttpStatus);
        Assert.True(s.Revoke(a.Record!.Id));
        Assert.Null(s.Validate(a.Key));
        Assert.Equal(TagKeyState.Revoked, s.StateOf(a.Key));
        Assert.Equal(TagRegisterStatus.Revoked, s.Register(TagAccessMode.Open, 42, "A again", null).Status);
        Assert.True(s.Reset(a.Record.Id));
        Assert.Equal(TagKeyState.Unknown, s.StateOf(a.Key));
        Assert.Equal(TagRegisterStatus.Ok, s.Register(TagAccessMode.Open, 42, "A again", null).Status);
        // server id 0 (exvs2-client) never conflicts
        Assert.Equal(TagRegisterStatus.Ok, s.Register(TagAccessMode.Open, 0, "X", null).Status);
        Assert.Equal(TagRegisterStatus.Ok, s.Register(TagAccessMode.Open, 0, "Y", null).Status);
    }

    [Fact]
    public void ServerIdsSeenOnSharedSecretCallsNeedTheSecretToRegister()
    {
        var s = New();
        s.NoteLegacyServerId(7);
        Assert.Equal(TagRegisterStatus.ServerIdTaken, s.Register(TagAccessMode.Open, 7, "Squatter", null).Status);
        Assert.Equal(TagRegisterStatus.Ok, s.Register(TagAccessMode.Open, 7, "Owner", null, presentedLegacy: true).Status);
    }

    [Fact]
    public void PresentingTheCurrentKeyRotatesIt_OldKeyStopsAndClaimsMove()
    {
        var s = New();
        var a = s.Register(TagAccessMode.Invite, 5, "A", null, presentedLegacy: true);
        var keyId = a.Record!.Id;
        Assert.Equal(TagPilotCheck.Allowed, s.CheckPilot(keyId, 5_000_001));
        var rot = s.Register(TagAccessMode.Invite, 5, "A2", null, presentedKey: a.Key);   // no invite needed to rotate
        Assert.Equal(TagRegisterStatus.Ok, rot.Status);
        Assert.True(rot.Rotated);
        Assert.Null(s.Validate(a.Key));
        Assert.NotNull(s.Validate(rot.Key));
        Assert.Single(s.Keys());
        Assert.True(s.Keys().Single().Trusted);
        Assert.Equal(1, s.PilotClaimCount(rot.Record!.Id));
    }

    [Fact]
    public void MaxKeysCapsRegistration()
    {
        var s = New();
        s.MaxKeys = 2;
        s.Register(TagAccessMode.Open, 0, "A", null);
        s.Register(TagAccessMode.Open, 0, "B", null);
        var r = s.Register(TagAccessMode.Open, 0, "C", null);
        Assert.Equal(TagRegisterStatus.Full, r.Status);
        Assert.Equal(507, r.HttpStatus);
    }

    [Fact]
    public void PilotClaims_FirstKeyWins_OthersRefusedUntilIdleOrReleased()
    {
        var s = New();
        var a = s.Register(TagAccessMode.Open, 0, "A", null).Record!;
        var b = s.Register(TagAccessMode.Open, 0, "B", null).Record!;
        Assert.Equal(TagPilotCheck.Allowed, s.CheckPilot(a.Id, 1234));
        Assert.Equal(TagPilotCheck.Allowed, s.CheckPilot(a.Id, 1234));
        Assert.Equal(TagPilotCheck.ClaimedByOther, s.CheckPilot(b.Id, 1234));
        Assert.Equal(TagPilotCheck.Allowed, s.CheckPilot(b.Id, 0));
        Assert.True(s.ReleasePilot(1234));
        Assert.Equal(TagPilotCheck.Allowed, s.CheckPilot(b.Id, 1234));
        Assert.Equal(TagPilotCheck.ClaimedByOther, s.CheckPilot(a.Id, 1234));
        _now = _now.AddDays(31);   // b went idle
        Assert.Equal(TagPilotCheck.Allowed, s.CheckPilot(a.Id, 1234));
    }

    [Fact]
    public void PilotClaims_RevokedHolderReleases_AndSharedSecretPilotsAreTaken()
    {
        var s = New();
        var a = s.Register(TagAccessMode.Open, 0, "A", null).Record!;
        var b = s.Register(TagAccessMode.Open, 0, "B", null).Record!;
        s.CheckPilot(a.Id, 99);
        s.Revoke(a.Id);
        Assert.Equal(TagPilotCheck.Allowed, s.CheckPilot(b.Id, 99));
        s.NoteLegacyPilot(555);
        Assert.Equal(TagPilotCheck.ClaimedByOther, s.CheckPilot(b.Id, 555));
        s.PilotClaimIdle = null;   // forever
        _now = _now.AddDays(400);
        Assert.Equal(TagPilotCheck.ClaimedByOther, s.CheckPilot(b.Id, 555));
    }

    [Fact]
    public void StatePersistsAndAnotherProcessesChangesAreReloaded()
    {
        var server = New();
        var a = server.Register(TagAccessMode.Open, 3, "A", null);
        var cli = New();   // e.g. the tag-keys command line
        Assert.Single(cli.Keys());
        Assert.True(cli.Revoke(a.Record!.Id));
        File.SetLastWriteTimeUtc(File_, DateTime.UtcNow.AddSeconds(5));   // make sure the stamp differs on coarse file systems
        _sec += 5;   // past the poll interval
        Assert.Null(server.Validate(a.Key));
    }

    [Fact]
    public void LastSeenIsSavedOnFlush()
    {
        var s = New();
        s.TouchSaveInterval = TimeSpan.FromHours(1);
        var a = s.Register(TagAccessMode.Open, 0, "A", null);
        _now = _now.AddMinutes(10);
        s.Validate(a.Key);
        s.Flush();
        Assert.Equal(_now, New().Keys().Single().LastSeenUtc);
    }

    [Fact]
    public void InMemoryStoreWorksWithoutAFile()
    {
        var s = new TagKeyStore();
        var r = s.Register(TagAccessMode.Open, 0, "A", null);
        Assert.NotNull(s.Validate(r.Key));
    }

    [Fact]
    public void KeysAreUnique()
    {
        var s = New();
        var keys = Enumerable.Range(0, 20).Select(i => s.Register(TagAccessMode.Open, 0, "S" + i, null).Key).ToHashSet();
        Assert.Equal(20, keys.Count);
        Assert.All(keys, k => Assert.True(k!.Length > 40));
    }

    // ---- which pilots a call acts for ----

    private sealed class Friend { public uint FromPilotId { get; set; } public uint ToPilotId { get; set; } }
    private sealed class Room { public uint OwnerPilotId { get; set; } public string Name { get; set; } = ""; }
    private sealed class Bulk { public uint PilotId { get; set; } public List<uint> Others { get; set; } = new(); }

    [Fact]
    public void ActingPilotsAreTheCallersOwnNotTheTargets()
    {
        var p = TagKeyScope.ActingPilots(new Dictionary<string, object?>
        {
            ["body"] = new Friend { FromPilotId = 11, ToPilotId = 22 },
        });
        Assert.Equal(new uint[] { 11 }, p);
        Assert.Equal(new uint[] { 7 }, TagKeyScope.ActingPilots(new Dictionary<string, object?> { ["b"] = new Room { OwnerPilotId = 7 } }));
        Assert.Equal(new uint[] { 3 }, TagKeyScope.ActingPilots(new Dictionary<string, object?> { ["b"] = new Bulk { PilotId = 3, Others = { 4, 5 } } }));
        Assert.Equal(new uint[] { 9 }, TagKeyScope.ActingPilots(new Dictionary<string, object?> { ["pilotId"] = 9u }));
        Assert.Equal(new uint[] { 10 }, TagKeyScope.ActingPilots(new Dictionary<string, object?> { ["pilotId"] = "10" }));
        Assert.Empty(TagKeyScope.ActingPilots(new Dictionary<string, object?> { ["pilotId"] = "abc", ["code"] = "X", ["ct"] = CancellationToken.None }));
        Assert.Empty(TagKeyScope.ActingPilots(new Dictionary<string, object?> { ["b"] = new Bulk { PilotId = 0 } }));
    }

    [Fact]
    public void CliRevokeIsNotWrittenOverByTheServerWithinTheReloadWindow()
    {
        // [2026-11-22 bug hunt] the running server re-reads the file at most every 2 s; a change it saves at once (or a
        // timestamp save) must not write its older copy over a revoke the operator CLI made in that window
        var server = New();
        var a = server.Register(TagAccessMode.Open, 0, "Shop A", null);
        Assert.NotNull(server.Validate(a.Key));   // server has looked at the file just now
        var cli = New();
        Assert.True(cli.Revoke(a.Record!.Id));
        // same monotonic second: the server's throttled reload would skip the file
        var b = server.Register(TagAccessMode.Open, 0, "Shop B", null);
        Assert.Equal(TagRegisterStatus.Ok, b.Status);
        var fresh = New();
        Assert.Null(fresh.Validate(a.Key));
        Assert.NotNull(fresh.Validate(b.Key));

        // timestamp-only save (pilot claim) after another CLI revoke
        server.TouchSaveInterval = TimeSpan.Zero;
        Thread.Sleep(30);
        Assert.True(New().Revoke(b.Record!.Id));
        var c = server.Register(TagAccessMode.Open, 0, "Shop C", null);
        Thread.Sleep(30);   // file times tick every few ms on Linux; real CLI edits are seconds apart
        Assert.True(New().Reset(c.Record!.Id));
        _now += TimeSpan.FromSeconds(1);
        server.CheckPilot(c.Record!.Id, 4242);
        var after = New();
        Assert.Null(after.Validate(b.Key));
        Assert.Null(after.Validate(c.Key));
    }

    [Fact]
    public void ACliChangeDoesNotDropUnsavedPilotClaims()
    {
        // [2026-11-22 bug hunt] found by a restart probe: a claim kept only in memory (saved every 5 min) was lost when
        // the server re-read the file after any CLI command, so after a restart another key could take that pilot
        var server = New();
        var a = server.Register(TagAccessMode.Open, 0, "Shop A", null);
        var b = server.Register(TagAccessMode.Open, 0, "Shop B", null);
        var x = server.Register(TagAccessMode.Open, 0, "Shop X", null);
        Assert.Equal(TagPilotCheck.Allowed, server.CheckPilot(a.Record!.Id, 5001));   // unsaved claim
        server.NoteLegacyPilot(5002);
        Thread.Sleep(30);
        Assert.True(New().Revoke(x.Record!.Id));   // operator CLI, unrelated key
        _sec += 5;
        Assert.Equal(TagPilotCheck.ClaimedByOther, server.CheckPilot(b.Record!.Id, 5001));   // reload kept A's claim
        server.Flush();   // shutdown
        var after = New();
        Assert.Equal(TagPilotCheck.ClaimedByOther, after.CheckPilot(b.Record!.Id, 5001));
        Assert.Equal(TagPilotCheck.ClaimedByOther, after.CheckPilot(b.Record!.Id, 5002));
        Assert.Null(after.Validate(x.Key));
    }

    [Fact]
    public void ACliReleaseOrRevokeStillWinsOverTheServersMemory()
    {
        var server = New();
        var a = server.Register(TagAccessMode.Open, 0, "Shop A", null);
        var b = server.Register(TagAccessMode.Open, 0, "Shop B", null);
        var c = server.Register(TagAccessMode.Open, 0, "Shop C", null);
        server.CheckPilot(a.Record!.Id, 6001);
        server.CheckPilot(c.Record!.Id, 6002);
        server.Flush();
        _now += TimeSpan.FromHours(2);
        server.CheckPilot(a.Record!.Id, 6001);   // renewed in memory only
        server.CheckPilot(c.Record!.Id, 6002);
        Thread.Sleep(30);
        var cli = New();
        Assert.True(cli.ReleasePilot(6001));
        Assert.True(cli.Revoke(c.Record!.Id));
        _sec += 5;
        Assert.Equal(TagPilotCheck.Allowed, server.CheckPilot(b.Record!.Id, 6001));   // released: B may take it
        server.Flush();
        var after = New();
        Assert.Equal(TagPilotCheck.ClaimedByOther, after.CheckPilot(a.Record!.Id, 6001));   // now B's
        Assert.Equal(TagPilotCheck.Allowed, after.CheckPilot(b.Record!.Id, 6002));   // C revoked: claim gone
    }
}

