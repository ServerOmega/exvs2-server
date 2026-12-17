using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ServerInfinite.Controllers.UI;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-12-17 server accounts] Accounts, roles, permissions, first-time setup code and the upgrade path.</summary>
public sealed class OperatorAccountStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("opacct-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Create_Validates_HashesWithSalt_AndNamesIgnoreCase()
    {
        var s = OperatorAccountStore.InMemory();
        Assert.False(s.Create("ab", "long-enough-pw", "admin", null).Ok);
        Assert.False(s.Create("bad name", "long-enough-pw", "admin", null).Ok);
        Assert.False(s.Create("alice", "short", "admin", null).Ok);
        Assert.False(s.Create("alice", "long-enough-pw", "root", null).Ok);
        var a = s.Create("Alice", "long-enough-pw", "admin", null);
        var b = s.Create("bob", "long-enough-pw", "operator", new[] { "moderation", "MODERATION", "not-a-permission" });
        Assert.True(a.Ok && b.Ok);
        Assert.False(s.Create("alice", "long-enough-pw", "operator", null).Ok); // taken
        Assert.Equal(new[] { "moderation" }, b.Account!.Permissions);
        Assert.NotEqual(a.Account!.PasswordHash, b.Account.PasswordHash); // same password, different salt
        Assert.DoesNotContain("long-enough-pw", a.Account.PasswordHash);
        Assert.True(OperatorPassword.Verify("long-enough-pw", s.ByUsername("ALICE")!.PasswordHash));
    }

    [Fact]
    public void LastAdmin_CantBeDeleted_Demoted_OrTurnedOff()
    {
        var s = OperatorAccountStore.InMemory();
        var admin = s.Create("admin", "long-enough-pw", "admin", null).Account!;
        var op = s.Create("op1", "long-enough-pw", "operator", null).Account!;
        Assert.False(s.Delete(admin.Id).Ok);
        Assert.False(s.Update(admin.Id, "operator", null, null).Ok);
        Assert.False(s.Update(admin.Id, null, null, true).Ok);
        Assert.True(s.Update(op.Id, "admin", null, null).Ok); // a second admin...
        Assert.True(s.Update(admin.Id, null, null, true).Ok);  // ...lets the first be turned off
        Assert.False(s.Delete(op.Id).Ok);                      // but now op1 is the only enabled admin
        Assert.True(s.Update(admin.Id, null, null, false).Ok);
        Assert.True(s.Delete(op.Id).Ok);
        Assert.Equal(1, s.EnabledAdmins);
    }

    [Fact]
    public void File_IsPersisted_OwnerOnly_AndReloaded()
    {
        var path = Path.Combine(_dir, "Data", "operator-accounts.json");
        var s = new OperatorAccountStore(path, null, 20_000);
        s.Create("admin", "long-enough-pw", "admin", null);
        s.Create("mod", "long-enough-pw", "operator", new[] { "moderation" });
        Assert.True(File.Exists(path));
        Assert.DoesNotContain("long-enough-pw", File.ReadAllText(path));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        var again = new OperatorAccountStore(path, null, 20_000);
        Assert.Equal(2, again.Count);
        Assert.Equal(new[] { "moderation" }, again.ByUsername("mod")!.Permissions);
    }

    [Fact]
    public void UnreadableFile_IsSetAside_SoSetupCanStartOver()
    {
        var path = Path.Combine(_dir, "operator-accounts.json");
        File.WriteAllText(path, "{ not json");
        var s = new OperatorAccountStore(path, null, 20_000);
        Assert.False(s.HasAny);
        Assert.NotNull(s.UnreadableFileMovedTo);
        Assert.True(File.Exists(s.UnreadableFileMovedTo));
    }
}

public sealed class OperatorSetupCodeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("opcode-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Code_IsWrittenOwnerOnly_IgnoresDashesAndCase_AndClears()
    {
        var path = Path.Combine(_dir, "Data", "operator-setup-code.txt");
        var c = new OperatorSetupCode(path);
        Assert.False(c.Verify("anything"));
        var code = c.Generate();
        Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}-[A-Z2-9]{4}$", code);
        Assert.Equal(code, File.ReadAllText(path).Trim());
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.True(c.Verify(code));
        Assert.True(c.Verify(code.Replace("-", "").ToLowerInvariant()));
        Assert.False(c.Verify(code[..^1]));
        var next = c.Generate();
        if (next != code) Assert.False(c.Verify(code)); // a new start makes a new code
        c.Clear();
        Assert.False(c.Verify(next));
        Assert.False(File.Exists(path));
    }
}

public sealed class OperatorFirstAdminTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("opfirst-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }
    private static readonly IPAddress Lan = IPAddress.Parse("192.168.1.40");

    [Fact]
    public void SetupCode_CreatesTheAdmin_Once_AndSignsIn()
    {
        var cfg = new CardServerConfig();
        var code = new OperatorSetupCode(null);
        var a = TestOperators.Empty(cfg, null, code);
        var c = code.Generate();
        Assert.Equal(OperatorAccess.FirstAdminResult.WrongCode, a.CreateFirstAdmin(Lan, "WRONG-CODE-0", null, "owner", "long-enough-pw", out _, out _));
        Assert.Equal(OperatorAccess.FirstAdminResult.Ok, a.CreateFirstAdmin(Lan, c, null, "owner", "long-enough-pw", out var s, out _));
        Assert.True(a.Resolve(Lan, s)!.IsAdmin);
        Assert.False(code.Active);
        Assert.False(a.IsOperator(IPAddress.Loopback, null)); // sign-in everywhere, the server PC included
        Assert.True(a.IsOperator(IPAddress.Loopback, s));
        Assert.Equal(OperatorAccess.FirstAdminResult.AlreadyDone, a.CreateFirstAdmin(Lan, c, null, "second", "long-enough-pw", out _, out _));
        Assert.Equal(1, a.Accounts.Count);
    }

    [Fact]
    public void WrongCodes_AreRateLimited()
    {
        var code = new OperatorSetupCode(null);
        var a = TestOperators.Empty(new CardServerConfig(), null, code);
        var c = code.Generate();
        for (var i = 0; i < OperatorAccess.MaxFailuresPerMinute; i++) a.CreateFirstAdmin(Lan, "AAAA-AAAA-AAAA", null, "owner", "long-enough-pw", out _, out _);
        Assert.Equal(OperatorAccess.FirstAdminResult.TooMany, a.CreateFirstAdmin(Lan, c, null, "owner", "long-enough-pw", out _, out _));
    }

    [Fact]
    public void Upgrade_OldPassword_WorksOnce_ThenIsRetiredFromServerJson()
    {
        var path = Path.Combine(_dir, "server.json");
        File.Copy(Path.Combine(ServerJsonStoreTests.RepoRoot(), "Server-Infinite", "Configurations", "server.json"), path);
        var store = new ServerJsonStore(path);
        store.Update(s => ServerJsonStore.Obj(s, "WebSetup")["OperatorPasswordHash"] = OperatorPassword.Hash("old-operator-pw", 20_000));
        var live = store.ReadConfig();
        live.WebSetup.Completed = true;
        var access = TestOperators.Empty(live);
        var svc = new OperatorSettingsService(store, Options.Create(live), access, new NotBuiltImageLabeler(), new ListLogger<OperatorSettingsService>());
        Assert.True(access.LegacyPasswordSet);
        Assert.False(access.IsOperator(IPAddress.Loopback, null)); // nothing works until the admin exists
        var st = svc.Status(Lan, null);
        Assert.True(st.NeedsFirstAdmin && st.LegacyPasswordSet && !st.IsOperator);

        var ctl = new OperatorAccountsController(access, svc) { ControllerContext = Ctx(Lan) };
        var bad = ctl.FirstAdmin(new OperatorFirstAdminRequest { LegacyPassword = "nope-nope", Username = "owner", Password = "new-long-password" }).Value!;
        Assert.False(bad.Success);
        var ok = ctl.FirstAdmin(new OperatorFirstAdminRequest { LegacyPassword = "old-operator-pw", Username = "owner", Password = "new-long-password" }).Value!;
        Assert.True(ok.Success);
        Assert.False(access.LegacyPasswordSet);
        Assert.Equal("", live.WebSetup.OperatorPasswordHash);
        Assert.Equal("", store.ReadConfig().WebSetup.OperatorPasswordHash); // retired on disk too
        Assert.Equal(OperatorAccess.LoginResult.Ok, access.Login(Lan, "owner", "new-long-password", out _));
        Assert.Equal(OperatorAccess.LoginResult.Wrong, access.Login(Lan, "owner", "old-operator-pw", out _));
    }

    internal static ControllerContext Ctx(IPAddress ip, string? session = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = ip;
        if (session is not null) ctx.Request.Headers[OperatorAccess.SessionHeader] = session;
        return new ControllerContext { HttpContext = ctx };
    }
}

public sealed class OperatorPermissionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("opperm-").FullName;
    private readonly OperatorAccess _access;
    private readonly OperatorSettingsService _svc;
    private static readonly IPAddress Lan = IPAddress.Parse("192.168.1.60");

    public OperatorPermissionTests()
    {
        var path = Path.Combine(_dir, "server.json");
        File.Copy(Path.Combine(ServerJsonStoreTests.RepoRoot(), "Server-Infinite", "Configurations", "server.json"), path);
        var store = new ServerJsonStore(path);
        var live = store.ReadConfig();
        _access = TestOperators.With(live);
        _svc = new OperatorSettingsService(store, Options.Create(live), _access, new NotBuiltImageLabeler(), new ListLogger<OperatorSettingsService>());
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private string SignIn(string user, string role, params string[] perms)
    {
        Assert.True(_access.Accounts.Create(user, "long-enough-pw", role, perms).Ok);
        Assert.Equal(OperatorAccess.LoginResult.Ok, _access.Login(Lan, user, "long-enough-pw", out var s));
        return s!;
    }

    private static int Code<T>(ActionResult<T> r) => r.Result is ObjectResult o ? o.StatusCode ?? 200 : 200;
    private static int Code(IActionResult r) => r is ObjectResult o ? o.StatusCode ?? 200 : r is ContentResult ? 200 : 200;

    [Fact]
    public void PermissionList_IsKnownAndStable()
    {
        Assert.Equal(new[] { "players", "players_manage", "moderation", "player_ips", "settings", "games", "lmhub", "masterlist", "tagkeys", "matchlog", "config_view", "config_matchmaking", "config_lm", "config_card", "restart", "dashboard", "logs", "updates", "backups", "maintenance", "federation", "security", "cards", "cards_manage" }, OperatorPermissions.All);
        Assert.Equal(new[] { "settings", "matchlog" }, OperatorPermissions.Normalize(new[] { "matchlog", "x", "Settings" }));
    }

    [Fact]
    public void Operator_GetsOnlyTickedPermissions_OnTheServerSide()
    {
        var modOnly = SignIn("mod", "operator", "moderation");
        var settings = new OperatorController(_access, _svc) { ControllerContext = OperatorFirstAdminTests.Ctx(Lan, modOnly) };
        Assert.Equal(403, Code(settings.Settings()));
        Assert.Equal(403, Code(settings.Save(new OperatorSettingsRequest { ServerName = "x" })));
        Assert.Equal(403, Code(settings.GenerateTagSecret()));
        Assert.Equal(403, Code(new MatchLogOperatorController(_access) { ControllerContext = OperatorFirstAdminTests.Ctx(Lan, modOnly) }.Get()));
        var st = settings.Status().Value!;
        Assert.True(st.IsOperator);
        Assert.False(st.IsAdmin);
        Assert.Equal(new[] { "moderation" }, st.Permissions);

        var setter = SignIn("setter", "operator", "settings", "matchlog");
        var c2 = new OperatorController(_access, _svc) { ControllerContext = OperatorFirstAdminTests.Ctx(Lan, setter) };
        Assert.Equal(200, Code(c2.Settings()));
        Assert.True(c2.Save(new OperatorSettingsRequest { ServerName = "Renamed" }).Value!.Success);
        Assert.Equal(403, Code(c2.Save(new OperatorSettingsRequest { LoopbackIsOperator = false }))); // admin only
        Assert.Equal(200, Code(new MatchLogOperatorController(_access) { ControllerContext = OperatorFirstAdminTests.Ctx(Lan, setter) }.Get()));
    }

    [Fact]
    public void Accounts_AreAdminOnly_AndChangesEndSessionsRightAway()
    {
        var op = SignIn("op1", "operator", "settings");
        var asOp = new OperatorAccountsController(_access) { ControllerContext = OperatorFirstAdminTests.Ctx(Lan, op) };
        Assert.Equal(403, Code(asOp.List()));
        Assert.Equal(403, Code(asOp.Create(new OperatorAccountCreateRequest { Username = "sneaky", Password = "long-enough-pw", Role = "admin" })));

        Assert.Equal(OperatorAccess.LoginResult.Ok, _access.Login(Lan, "admin", TestOperators.Password, out var adm));
        var asAdmin = new OperatorAccountsController(_access) { ControllerContext = OperatorFirstAdminTests.Ctx(Lan, adm) };
        var list = asAdmin.List().Value!;
        Assert.Equal(2, list.Accounts.Count);
        Assert.DoesNotContain("pbkdf2", JsonSerializer.Serialize(list));
        var adminRow = list.Accounts.Single(a => a.IsYou);
        Assert.Equal(400, Code(asAdmin.Delete(adminRow.Id)));                                       // not yourself
        Assert.Equal(400, Code(asAdmin.Update(adminRow.Id, new OperatorAccountUpdateRequest { Role = "operator" })));
        var opId = list.Accounts.Single(a => a.Username == "op1").Id;

        Assert.True(asAdmin.Update(opId, new OperatorAccountUpdateRequest { Permissions = new() { "moderation" } }).Value!.Success);
        Assert.False(_access.Can(Lan, op, OperatorPermissions.Settings)); // takes effect on the next request
        Assert.True(_access.Can(Lan, op, OperatorPermissions.Moderation));

        Assert.True(asAdmin.ResetPassword(opId, new OperatorAccountPasswordRequest { Password = "brand-new-pw" }).Value!.Success);
        Assert.False(_access.HasSession(op)); // a reset ends their sign-ins
        Assert.Equal(OperatorAccess.LoginResult.Ok, _access.Login(Lan, "op1", "brand-new-pw", out var op2));
        Assert.True(asAdmin.Update(opId, new OperatorAccountUpdateRequest { Disabled = true }).Value!.Success);
        Assert.False(_access.HasSession(op2));
        Assert.Equal(OperatorAccess.LoginResult.Wrong, _access.Login(Lan, "op1", "brand-new-pw", out _));
        Assert.True(asAdmin.Delete(opId).Value!.Success);
    }

    [Fact]
    public void ChangeOwnPassword_NeedsTheCurrentOne_AndGivesANewSession()
    {
        var op = SignIn("op1", "operator");
        var c = new OperatorAccountsController(_access) { ControllerContext = OperatorFirstAdminTests.Ctx(Lan, op) };
        Assert.Equal(400, Code(c.ChangeMine(new OperatorAccountPasswordRequest { CurrentPassword = "wrong-one!", Password = "next-password" })));
        var ok = c.ChangeMine(new OperatorAccountPasswordRequest { CurrentPassword = "long-enough-pw", Password = "next-password" }).Value!;
        Assert.True(ok.Success);
        Assert.False(_access.HasSession(op));
        Assert.True(_access.HasSession(ok.Session));
    }

    [Fact]
    public void Username_IsLockedAfterTooManyWrongPasswords_FromAnyAddress()
    {
        SignIn("victim", "operator");
        for (var i = 0; i < OperatorAccess.MaxFailuresPerUser; i++)
            _access.Login(IPAddress.Parse("10.0.0." + (i + 1)), "victim", "wrong-password", out _);
        Assert.Equal(OperatorAccess.LoginResult.TooMany, _access.Login(IPAddress.Parse("10.0.1.1"), "victim", "long-enough-pw", out _));
    }
}
