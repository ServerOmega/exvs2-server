using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ServerInfinite.Controllers.UI;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-12-17] Operator player list (cached snapshot, permissions, IPs), audit log, All options page.</summary>
public sealed class OperatorPlayerListTests
{
    private static readonly IPAddress Lan = IPAddress.Parse("192.168.1.70");

    private static PlayerListReply Reply(params PlayerListRow[] rows) =>
        new("mms", "1", rows.Length, 0, 0, 0, DateTime.UtcNow, 5, rows);

    private static (OperatorPlayerList list, Func<int> publicCalls, Action<double> advance) Make(PlayerPresenceStore presence, PlayerListReply reply)
    {
        var now = 1000.0;
        var calls = 0;
        var list = new OperatorPlayerList(() => { calls++; return reply; }, t => presence.OperatorSnapshot(t, 90), () => now);
        return (list, () => calls, d => now += d);
    }

    [Fact]
    public void Snapshot_JoinsStates_IsCached_AndKeepsIps()
    {
        var presence = new PlayerPresenceStore();
        presence.Upsert(new PresenceReport { PilotId = 11, Name = "Alpha", Level = 50, ClientVersion = "0.9.0" }, 1000, IPAddress.Parse("203.0.113.5"));
        presence.Upsert(new PresenceReport { PilotId = 22, Name = "Bravo" }, 1000, IPAddress.Parse("::ffff:198.51.100.7"));
        var reply = Reply(new PlayerListRow("Alpha", "inMatch", "Ranked", "wired", "stable") { PilotId = 11 },
                          new PlayerListRow("Bravo", "searching", "Casual", "wired", "stable") { PilotId = 22 });
        var (list, calls, advance) = Make(presence, reply);
        var s = list.Get();
        Assert.Equal(2, s.Rows.Count);
        Assert.Equal("battle", s.Rows[0].State);
        Assert.Equal(50u, s.Rows[0].Level);
        Assert.Equal("203.0.113.5", s.Rows[0].Ip);
        Assert.Equal("198.51.100.7", s.Rows[1].Ip); // mapped IPv4 shown plainly
        Assert.Equal(1, s.Searching);
        for (var i = 0; i < 50; i++) list.Get();
        Assert.Equal(1, calls()); // cached: refreshing the page doesn't touch the matchmaker
        advance(OperatorPlayerList.CacheSeconds + 0.1);
        list.Get();
        Assert.Equal(2, calls());
    }

    [Fact]
    public void Query_FiltersAndPages()
    {
        var presence = new PlayerPresenceStore();
        for (uint i = 1; i <= 30; i++) presence.Upsert(new PresenceReport { PilotId = i, Name = "P" + i }, 1000);
        var (list, _, _) = Make(presence, Reply());
        var s = list.Get();
        var (page, total) = OperatorPlayerList.Query(s, null, "idle", 1, 10);
        Assert.Equal(30, total);
        Assert.Equal(10, page.Count);
        Assert.Single(OperatorPlayerList.Query(s, "P17", null, 0, 50).Page);
        Assert.Empty(OperatorPlayerList.Query(s, null, "battle", 0, 50).Page);
    }

    [Fact]
    public void Controller_NeedsPermission_HidesIpsWithoutIt_AndAuditsActions()
    {
        var cfg = new CardServerConfig();
        var access = TestOperators.With(cfg);
        var presence = new PlayerPresenceStore();
        presence.Upsert(new PresenceReport { PilotId = 11, Name = "Alpha" }, 1000, IPAddress.Parse("203.0.113.5"));
        var (list, _, _) = Make(presence, Reply());
        var audit = OperatorAuditLog.InMemory();
        string Sign(string u, params string[] p)
        {
            Assert.True(access.Accounts.Create(u, "long-enough-pw", "operator", p).Ok);
            access.Login(Lan, u, "long-enough-pw", out var s);
            return s!;
        }
        OperatorPlayersController Ctl(string s) => new(access, list, null, audit) { ControllerContext = OperatorFirstAdminTests.Ctx(Lan, s) };

        var none = Sign("nobody1");
        Assert.Equal(403, (Ctl(none).List(null, null).GetAwaiter().GetResult().Result as ObjectResult)?.StatusCode);
        var viewer = Sign("viewer1", "players");
        var v = Ctl(viewer).List(null, null).GetAwaiter().GetResult().Value!;
        Assert.Equal("", v.Players.Single().Ip);
        Assert.False(v.SeesIps);
        Assert.False(v.CanManage);
        Assert.Equal(403, (Ctl(viewer).CancelSearch(11).Result as ObjectResult)?.StatusCode);
        var ipper = Sign("ipper1", "players", "player_ips");
        Assert.Equal("203.0.113.5", Ctl(ipper).List(null, null).GetAwaiter().GetResult().Value!.Players.Single().Ip);
        Ctl(ipper).Detail(11).GetAwaiter().GetResult();
        Assert.Contains(audit.Recent(), e => e.Who == "ipper1" && e.Action == "viewed player" && e.Target.Contains("Alpha"));
    }
}

public sealed class OperatorAuditLogTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("opaudit-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Entries_AreKeptNewestFirst_WrittenToFile_AndReloaded()
    {
        var path = Path.Combine(_dir, "Data", "operator-audit.log");
        var log = new OperatorAuditLog(path);
        log.Add("admin", "created account", "mod1", "role operator");
        log.Add("mod1", "added card-ban", "123", "reason: spam");
        Assert.Equal("added card-ban", log.Recent()[0].Action);
        Assert.Single(log.Recent(search: "spam"));
        log.Flush();
        Assert.Equal(2, File.ReadAllLines(path).Length);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        var again = new OperatorAuditLog(path);
        Assert.Equal(2, again.Recent().Count);
        again.Flush();
    }

    [Fact]
    public void AuditPage_IsAdminOnly()
    {
        var access = TestOperators.With(new CardServerConfig());
        access.Accounts.Create("op1x", "long-enough-pw", "operator", OperatorPermissions.All);
        access.Login(IPAddress.Parse("192.168.1.9"), "op1x", "long-enough-pw", out var s);
        var c = new OperatorAuditController(access, OperatorAuditLog.InMemory()) { ControllerContext = OperatorFirstAdminTests.Ctx(IPAddress.Parse("192.168.1.9"), s) };
        Assert.Equal(403, (c.Get(null).Result as ObjectResult)?.StatusCode); // even with every permission ticked
        var admin = new OperatorAuditController(access, OperatorAuditLog.InMemory()) { ControllerContext = OperatorFirstAdminTests.Ctx(IPAddress.Loopback, TestOperators.AdminSession(access)) };
        Assert.True(admin.Get(null).Value!.Success);
    }
}

public sealed class ConfigOptionsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("opopts-").FullName;
    private readonly ServerJsonStore _store;
    private readonly CardServerConfig _live;
    private readonly OperatorAuditLog _audit = OperatorAuditLog.InMemory();
    private readonly ConfigOptionsService _svc;

    public ConfigOptionsTests()
    {
        var path = Path.Combine(_dir, "server.json");
        File.Copy(Path.Combine(ServerJsonStoreTests.RepoRoot(), "Server-Infinite", "Configurations", "server.json"), path);
        _store = new ServerJsonStore(path);
        _live = _store.ReadConfig();
        _svc = new ConfigOptionsService(_store, Options.Create(_live), _audit);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static OperatorPrincipal Admin => new("a", "admin", true, Array.Empty<string>(), false);
    private static OperatorPrincipal Op(params string[] p) => new("o", "op", false, p, false);

    [Fact]
    public void Discovery_FindsTheCardServer_Matchmaking_AndLmOptions()
    {
        var all = ConfigOptions.All;
        Assert.True(all.Count > 400, "found " + all.Count);
        Assert.Contains(all, o => o.Path == "OnlineMatching.MatchUrl" && o.Group == ConfigOptions.GroupMatchmaking);
        Assert.Contains(all, o => o.Path.StartsWith("LmHub.") && o.Group == ConfigOptions.GroupLm);
        Assert.Contains(all, o => o.Path == "DisableTelop" && o.Group == ConfigOptions.GroupCard && o.Kind == "toggle");
        Assert.Contains(all, o => o.Path == "OnlineTag.TagSecret" && o.Secret);
        Assert.Contains(all, o => o.Kind == "choice" && o.Choices!.Count > 1);
    }

    [Fact]
    public void Locked_ForwardData_NetcodeChecks_CantBeChanged()
    {
        var fd = ConfigOptions.Find("Relay.ForwardData")!;
        Assert.True(fd.Locked);
        Assert.All(ConfigOptions.All.Where(o => o.Path.StartsWith("NetcodeCheck.") || o.Path.StartsWith("HookLock.")), o => Assert.True(o.Locked));
        Assert.True(ConfigOptions.Find("WebSetup.LoopbackIsOperator")!.Locked); // retired: sign-in everywhere
        var r = _svc.Save(Admin, new ConfigSaveRequest { Changes = { new ConfigChange { Path = "Relay.ForwardData", Value = "true" } } });
        Assert.False(r.Success);
        Assert.Contains("locked", r.Messages.Single());
    }

    [Fact]
    public void Save_ValidatesAllOrNothing_BacksUp_AppliesLive_OrSaysRestart_AndAudits()
    {
        var bad = _svc.Save(Admin, new ConfigSaveRequest { Changes = { new() { Path = "ServerName", Value = "Fine" }, new() { Path = "DisableTelop", Value = "maybe" } } });
        Assert.False(bad.Success);
        Assert.NotEqual("Fine", _store.ReadConfig().ServerName);

        var ok = _svc.Save(Admin, new ConfigSaveRequest { Changes = { new() { Path = "ServerName", Value = "Fine" }, new() { Path = "DisableTelop", Value = "true" } } });
        Assert.True(ok.Success, string.Join(" ", ok.Messages));
        Assert.NotNull(ok.Backup);
        Assert.Equal("Fine", _live.ServerName);             // live option
        Assert.Contains("DisableTelop", ok.RestartNeeded);    // saved, applies after restart
        Assert.False(_live.DisableTelop);
        Assert.True(_store.ReadConfig().DisableTelop);
        var view = _svc.View(Admin);
        Assert.True(view.Sections.SelectMany(s => s.Options).Single(o => o.Path == "DisableTelop").PendingRestart);
        Assert.Contains(_audit.Recent(), e => e.Target == "DisableTelop" && e.Detail.Contains("\"false\" -> \"true\""));

        var reset = _svc.Save(Admin, new ConfigSaveRequest { Changes = { new() { Path = "DisableTelop", Reset = true } } });
        Assert.True(reset.Success);
        Assert.False(_store.ReadConfig().DisableTelop);
    }

    [Fact]
    public void Secrets_AreWriteOnly_AndMaskedInTheAuditLog()
    {
        var saved = _svc.Save(Admin, new ConfigSaveRequest { Changes = { new() { Path = "OnlineTag.TagSecret", Value = "super-secret-value-123" } } });
        Assert.True(saved.Success, string.Join(" ", saved.Messages));
        var json = JsonSerializer.Serialize(_svc.View(Admin));
        Assert.DoesNotContain("super-secret-value-123", json);
        Assert.DoesNotContain(_audit.Recent(), e => e.Detail.Contains("super-secret-value-123"));
        var row = _svc.View(Admin).Sections.SelectMany(s => s.Options).Single(o => o.Path == "OnlineTag.TagSecret");
        Assert.True(row.IsSet);
        Assert.Equal("", row.Running);
    }

    [Fact]
    public void Permissions_PerGroup_AdminSectionsAdminOnly()
    {
        var lmOnly = Op(OperatorPermissions.ConfigView, OperatorPermissions.ConfigLm);
        var lmPath = ConfigOptions.All.First(o => o.Group == ConfigOptions.GroupLm && !o.Locked && o.Kind == "toggle").Path;
        var cur = ConfigOptions.Show(ConfigOptions.Get(_store.ReadConfig(), ConfigOptions.Find(lmPath)!));
        Assert.True(_svc.Save(lmOnly, new ConfigSaveRequest { Changes = { new() { Path = lmPath, Value = cur == "true" ? "false" : "true" } } }).Success);
        Assert.False(_svc.Save(lmOnly, new ConfigSaveRequest { Changes = { new() { Path = "OnlineMatching.MatchUrl", Value = "" } } }).Success);
        Assert.False(_svc.Save(Op(OperatorPermissions.ConfigView, OperatorPermissions.ConfigCard, OperatorPermissions.ConfigMatchmaking, OperatorPermissions.ConfigLm),
            new ConfigSaveRequest { Changes = { new() { Path = "Security.AccessMode", Value = "Lan" } } }).Success); // admin only
        Assert.All(_svc.View(Op(OperatorPermissions.ConfigView)).Sections.SelectMany(s => s.Options), o => Assert.False(o.CanEdit));
    }

    [Theory]
    [InlineData("OnlineMatching.MatchUrl", false)]
    [InlineData("OnlineTag.TagSecret", true)]
    [InlineData("HubPass.KeyFile", false)]
    [InlineData("Api.ApiKey", true)]
    [InlineData("OnlineMatching.StunPass", true)]
    public void SecretNames(string path, bool secret) => Assert.Equal(secret, ConfigOptions.IsSecretName(path.Split('.')[^1]));
}

public sealed class OperatorCancelSearchTests
{
    [Fact]
    public void CancelSearch_UnknownPilot_DoesNothing()
    {
        var mm = new Matchmaker();
        Assert.False(mm.OperatorCancelSearch(0, 1));
        Assert.False(mm.OperatorCancelSearch(12345, 1));
    }
}
