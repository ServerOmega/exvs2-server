using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Controllers.UI;
using WebUIInfinite.Shared.Dto.Response;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using ServerInfinite.AutoUpdate;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-12-17 management] Dashboard, drain and scheduler, logs, backups, 2FA, sessions, allowlist, updates, peers, presets.</summary>
public class OperatorManagementTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "exvs2-mgmt-" + Guid.NewGuid().ToString("N"));
    public OperatorManagementTests() { Directory.CreateDirectory(_dir); MaintenanceGate.Set(false); }
    public void Dispose() { MaintenanceGate.Set(false); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private string P(string name) => Path.Combine(_dir, name);

    private string ServerJson(string extra = "")
    {
        var p = P("server.json");
        File.WriteAllText(p, "{ \"CardServerConfig\": { \"ServerName\": \"Old\", \"Relay\": { \"ForwardData\": false }" + extra + " } }");
        return p;
    }

    // ---- drain and scheduler ----
    [Fact]
    public void Drain_RestartsOnlyWhenBattlesFinish()
    {
        var inMatch = 2; var restarts = 0;
        var m = new MaintenanceService(null, () => (inMatch, 0), () => { restarts++; return "restarting"; }, startTimer: false);
        var msg = m.RestartNow("admin", drainFirst: true);
        Assert.Contains("Draining", msg);
        Assert.True(MaintenanceGate.Draining);
        Assert.Equal(0, restarts);
        m.Tick();
        Assert.Equal(0, restarts);
        inMatch = 0;
        m.Tick();
        Assert.Equal(1, restarts);
        m.StopDrain("admin");
        Assert.False(MaintenanceGate.Draining);
    }

    [Fact]
    public void Drain_GivesUpAfterTheLimit()
    {
        var now = new DateTime(2026, 12, 17, 10, 0, 0);
        var restarts = 0;
        var m = new MaintenanceService(null, () => (3, 0), () => { restarts++; return "r"; }, now: () => now, startTimer: false);
        m.RestartNow("admin", drainFirst: true, maxDrainMinutes: 10);
        now = now.AddMinutes(9);
        m.Tick();
        Assert.Equal(0, restarts);
        now = now.AddMinutes(2);
        m.Tick();
        Assert.Equal(1, restarts);
    }

    [Fact]
    public void Scheduler_DrainsBeforeTheTime_AndRestartsWhenDrained()
    {
        var now = new DateTime(2026, 12, 17, 4, 50, 0);
        var inMatch = 1; var restarts = 0;
        var m = new MaintenanceService(P("maint.json"), () => (inMatch, 0), () => { restarts++; return "r"; }, now: () => now, startTimer: false);
        Assert.Null(m.SaveSettings("admin", new MaintenanceSettings { RestartTimes = new() { "05:00" }, DrainMinutes = 5, MaxDrainMinutes = 15 }));
        m.Tick();
        Assert.False(MaintenanceGate.Draining);
        now = new DateTime(2026, 12, 17, 4, 56, 0);
        m.Tick();
        Assert.True(MaintenanceGate.Draining);
        now = new DateTime(2026, 12, 17, 5, 0, 30);
        m.Tick();
        Assert.Equal(0, restarts); // battle still running
        inMatch = 0;
        m.Tick();
        Assert.Equal(1, restarts);
        m.Tick();
        Assert.Equal(1, restarts); // once per scheduled time
    }

    [Fact]
    public void Scheduler_RejectsBadTimesAndDays()
    {
        var m = new MaintenanceService(null, () => (0, 0), () => "r", startTimer: false);
        Assert.NotNull(m.SaveSettings("a", new MaintenanceSettings { RestartTimes = new() { "25:00" } }));
        Assert.NotNull(m.SaveSettings("a", new MaintenanceSettings { Days = new() { "Funday" } }));
        Assert.Null(m.SaveSettings("a", new MaintenanceSettings { RestartTimes = new() { "05:00" }, Days = new() { "Monday" } }));
        Assert.Equal(new[] { "05:00" }, m.Settings.RestartTimes);
        Assert.Equal(new[] { "Mon" }, m.Settings.Days);
    }

    [Fact]
    public void Scheduler_SettingsPersist()
    {
        var path = P("maint.json");
        var m = new MaintenanceService(path, () => (0, 0), () => "r", startTimer: false);
        m.SaveSettings("a", new MaintenanceSettings { RestartTimes = new() { "03:30" } });
        var m2 = new MaintenanceService(path, () => (0, 0), () => "r", startTimer: false);
        Assert.Equal(new[] { "03:30" }, m2.Settings.RestartTimes);
    }

    // ---- logs ----
    [Fact]
    public void Logs_MaskIpsUnlessAllowed_AndSearch()
    {
        var logs = Path.Combine(_dir, "Logs");
        Directory.CreateDirectory(logs);
        var ip = "203." + "0.113.7";
        File.WriteAllText(Path.Combine(logs, "log-20261217.txt"), "info start\nError peer " + ip + " failed\ninfo other\n");
        var lm = new LogManager(_dir);
          var masked = lm.Tail(null, "peer", false, 50, showIps: false);
         Assert.Single(masked);
        Assert.DoesNotContain(ip, masked[0].Text);
        var raw = lm.Tail(null, "peer", false, 50, showIps: true);
        Assert.Contains(ip, raw[0].Text);
        Assert.Single(lm.Tail(null, null, true, 50, false));
    }

    [Fact]
    public void LogBundle_IsMaskedWithoutIpPermission()
    {
        var logs = Path.Combine(_dir, "Logs");
        Directory.CreateDirectory(logs);
        var ip = "198." + "51.100.9";
        File.WriteAllText(Path.Combine(logs, "log-20261217.txt"), "error from " + ip + "\n");
        var lm = new LogManager(_dir);
        var zip = lm.Bundle(7, false, out var n);
        Assert.True(n >= 1);
        using var z = new ZipArchive(new MemoryStream(zip));
        var all = string.Join("\n", z.Entries.Select(e => new StreamReader(e.Open()).ReadToEnd()));
        Assert.DoesNotContain(ip, all);
        var zip2 = lm.Bundle(7, true, out _);
        using var z2 = new ZipArchive(new MemoryStream(zip2));
        Assert.Contains(ip, string.Join("\n", z2.Entries.Select(e => new StreamReader(e.Open()).ReadToEnd())));
    }

    // ---- backups ----
    [Fact]
    public void Restore_KeepsLockedSettings_AndIsInHistory()
    {
        var store = new ServerJsonStore(ServerJson());
        var b = new ConfigBackupService(store);
        var r = b.Restore("admin", "{ \"CardServerConfig\": { \"ServerName\": \"New\", \"Relay\": { \"ForwardData\": true } } }");
        Assert.True(r.Success, r.Message);
        var cfg = store.ReadConfig();
        Assert.Equal("New", cfg.ServerName);
        Assert.False(cfg.Relay.ForwardData);
        Assert.Contains("Relay.ForwardData", r.Message);
        var h = b.History();
        Assert.NotEmpty(h);
        var back = b.Revert("admin", h[0].Id);
        Assert.True(back.Success, back.Message);
        Assert.Equal("Old", store.ReadConfig().ServerName);
    }

    [Fact]
    public void Restore_RejectsBadFilesAndPaths()
    {
        var store = new ServerJsonStore(ServerJson());
        var b = new ConfigBackupService(store);
        Assert.False(b.Restore("admin", "not json").Success);
        Assert.False(b.Restore("admin", "{ \"Other\": 1 }").Success);
        Assert.False(b.Revert("admin", "../../etc/passwd").Success);
        Assert.Equal("Old", store.ReadConfig().ServerName);
    }

    // ---- two-factor and sessions ----
    [Fact]
    public void Totp_Rfc6238Vector()
    {
        var key = Encoding.ASCII.GetBytes("12345678901234567890");
        Assert.Equal("287082", Totp.Code(key, 59 / 30));
        Assert.Equal("081804", Totp.Code(key, 1111111109 / 30));
        var secret = Totp.Base32(key);
        Assert.True(Totp.Verify(secret, Totp.Code(key, 100), DateTime.UnixEpoch.AddSeconds(3000), 0, out var used));
        Assert.Equal(100, used);
        Assert.False(Totp.Verify(secret, Totp.Code(key, 100), DateTime.UnixEpoch.AddSeconds(3000), 100, out _)); // no reuse
    }

    [Fact]
    public void TwoFactor_LoginNeedsCode_RecoveryCodeWorksOnce()
    {
        var access = TestOperators.With(new CardServerConfig());
        var acct = access.Accounts.ByUsername(TestOperators.Admin)!;
        var (secret, _) = access.BeginTotpSetup(acct);
        var key = Totp.FromBase32(secret);
        var step = (long)(DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds / 30;
        var confirm = access.ConfirmTotpSetup(acct, Totp.Code(key, step));
        Assert.True(confirm.Ok, confirm.Error);
        Assert.Equal(8, confirm.Recovery.Count);

        var ip = IPAddress.Parse("192.168.1.5");
        Assert.Equal(OperatorAccess.LoginResult.NeedsCode, access.Login(ip, TestOperators.Admin, TestOperators.Password, out var s, out var pending));
        Assert.Null(s);
        Assert.Equal(OperatorAccess.LoginResult.Wrong, access.LoginCode(ip, pending, "000000", out _));
        Assert.Equal(OperatorAccess.LoginResult.Ok, access.LoginCode(ip, pending, confirm.Recovery[0], out var session));
        Assert.NotNull(access.Resolve(ip, session));

        access.Login(ip, TestOperators.Admin, TestOperators.Password, out _, out var pending2);
        Assert.Equal(OperatorAccess.LoginResult.Wrong, access.LoginCode(ip, pending2, confirm.Recovery[0], out _)); // used
    }

    [Fact]
    public void Sessions_ListAndSignOutEverywhere()
    {
        var access = TestOperators.With(new CardServerConfig());
        var a = TestOperators.AdminSession(access);
        var b = TestOperators.AdminSession(access);
        var id = access.Accounts.ByUsername(TestOperators.Admin)!.Id;
        var list = access.Sessions(id, a, true);
        Assert.Equal(2, list.Count);
        Assert.Single(list.Where(x => x.Current));
        Assert.DoesNotContain(a, list.Select(x => x.Id)); // ids are hashes, not tokens
        Assert.Equal(2, access.EndSessionsOf(id));
        Assert.Null(access.Resolve(null, a));
        Assert.Null(access.Resolve(null, b));
    }

    [Fact]
    public void Sessions_OperatorCantEndSomeoneElses()
    {
        var access = TestOperators.With(new CardServerConfig());
        access.Accounts.Create("viewer1", "viewer-pass-1", OperatorAccount.RoleOperator, new[] { "security" });
        var admin = TestOperators.AdminSession(access);
        access.Login(IPAddress.Loopback, "viewer1", "viewer-pass-1", out var vs);
        var adminRow = access.Sessions(null, admin, true).First(x => x.Username == TestOperators.Admin);
        Assert.False(access.EndSession(adminRow.Id, access.Accounts.ByUsername("viewer1")!.Id));
        Assert.NotNull(access.Resolve(null, admin));
        Assert.NotNull(vs);
    }

    // ---- allowlist ----
    [Fact]
    public void Allowlist_RangesLoopbackAndLockoutGuard()
    {
        var sec = new OperatorSecuritySettings(P("sec.json"));
        Assert.True(sec.IsAllowed(IPAddress.Parse("192.0.2.1")));
        var s = sec.Get();
        s.OperatorAllowlist = new() { "192.0.2.0/24" };
        Assert.Null(sec.Save(s, IPAddress.Parse("192.0.2.9")));
        Assert.True(sec.IsAllowed(IPAddress.Parse("192.0.2.200")));
        Assert.False(sec.IsAllowed(IPAddress.Parse("198.51.100.1")));
        Assert.True(sec.IsAllowed(IPAddress.Loopback));
        var bad = sec.Get();
        bad.OperatorAllowlist = new() { "192.0.2.0/24" };
        Assert.NotNull(sec.Save(bad, IPAddress.Parse("198.51.100.1"))); // caller outside the list
        Assert.NotNull(OperatorSecuritySettings.CheckEntry("nope"));
        Assert.NotNull(OperatorSecuritySettings.CheckEntry("192.0.2.0/40"));
    }

    // ---- role presets, wizard ----
    [Fact]
    public void RolePresets_ModeratorAndViewer()
    {
        Assert.True(OperatorRolePresets.All.ContainsKey("moderator"));
        Assert.True(OperatorRolePresets.All.ContainsKey("viewer"));
        var viewer = OperatorRolePresets.All["viewer"];
        Assert.Contains("dashboard", viewer);
        Assert.DoesNotContain("players_manage", viewer);
        Assert.DoesNotContain("backups", viewer);
        Assert.All(OperatorRolePresets.All.Values.SelectMany(x => x), p => Assert.True(OperatorPermissions.IsKnown(p)));
    }

    [Fact]
    public void Wizard_HasTheOwnersStepsInOrder()
    {
        var steps = OperatorSettingsService.Steps;
        var want = new[] { "name", "keys", "master", "federation", "matchmaking", "card", "lm", "test" };
        var idx = want.Select(w => Array.IndexOf(steps, w)).ToList();
        Assert.DoesNotContain(-1, idx);
        Assert.Equal(idx.OrderBy(x => x), idx);
        var razor = File.ReadAllText(Path.Combine(RepoRoot(), "WebUIInfinite", "Client", "Pages", "Setup.razor"));
        Assert.Contains("\"name\", \"keys\", \"master\", \"federation\", \"matchmaking\", \"card\", \"lm\", \"test\", \"finish\"", razor);
        Assert.Contains("ImportConfig", razor);
    }

    internal static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Server-Infinite", "Server-Infinite.csproj"))) d = d.Parent;
        return d!.FullName;
    }

    // ---- updates ----
    [Fact]
    public void WebUpdate_RefusedWithoutHelper_ThenQueued()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "Data"));
        var u = new UpdateStatusService(_dir, () => new AutoUpdateConfigurations());
        Assert.False(u.RequestWebAction("check", "admin").Success);
        File.WriteAllText(WebUpdateRequests.ResultPath(_dir), JsonSerializer.Serialize(new WebUpdateResult { HelperSeenUtc = DateTime.UtcNow }));
        Assert.True(u.WebState().HelperInstalled);
        Assert.False(u.RequestWebAction("install", "admin").Success); // nothing staged
        Assert.False(u.RequestWebAction("rollback", "admin").Success); // no previous
        Assert.False(u.RequestWebAction("rm -rf", "admin").Success);
        Assert.True(u.RequestWebAction("check", "admin").Success);
        Assert.True(File.Exists(WebUpdateRequests.RequestPath(_dir)));
        Assert.False(u.RequestWebAction("check", "admin").Success); // one at a time
        var req = JsonSerializer.Deserialize<WebUpdateRequest>(File.ReadAllText(WebUpdateRequests.RequestPath(_dir)))!;
        Assert.Equal("check", req.Action);
    }

    [Fact]
    public async Task WebUpdate_OldRequestIsIgnored()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "Data"));
        File.WriteAllText(WebUpdateRequests.RequestPath(_dir), JsonSerializer.Serialize(new WebUpdateRequest { Action = "rollback", RequestedUtc = DateTime.UtcNow.AddHours(-2) }));
        var cfg = new AutoUpdateConfigurations();
        var state = _dir + "-update";
        try
        {
            var code = await WebUpdateRequests.RunAsync(new AutoUpdater(cfg, _dir, state, new NullHost()), _dir);
            Assert.Equal(AutoUpdater.ExitError, code);
            var res = WebUpdateRequests.ReadResult(_dir)!;
            Assert.Contains("hour", res.Message);
            Assert.False(File.Exists(WebUpdateRequests.RequestPath(_dir)));
        }
        finally { try { Directory.Delete(state, true); } catch (IOException) { } }
    }

    private sealed class NullHost : IUpdateHost
    {
        public DateTime UtcNow => DateTime.UtcNow;
        public Task DelayAsync(TimeSpan delay, CancellationToken ct) => Task.CompletedTask;
        public Task<string> GetStringAsync(string url, CancellationToken ct) => Task.FromResult("");
        public Task DownloadAsync(string url, string path, long maxBytes, CancellationToken ct) => Task.CompletedTask;
        public Task<StatusSnapshot?> GetStatusAsync(string url, CancellationToken ct) => Task.FromResult<StatusSnapshot?>(new StatusSnapshot("exvs2-mm", "0.0.0", 0, 0, 0, 0));
        public Task<bool> ServiceAsync(string verb, string service, CancellationToken ct) => Task.FromResult(true);
        public Task<int> RunApplyAsync(string runnerExe, IReadOnlyList<string> args, CancellationToken ct) => Task.FromResult(0);
        public void Log(string line) { }
    }

    // ---- federated server manager ----
    [Fact]
    public void FederationPeers_AddValidateRemove()
    {
        var store = new ServerJsonStore(ServerJson());
        var fp = new FederationPeersService(store);
        Assert.False(fp.Change("a", "add", "bad-id", "", "", null).Ok);
        Assert.False(fp.Change("a", "add", "srv1-abcdefgh12", "", "ftp://x", null).Ok);
        Assert.False(fp.Change("a", "add", "srv1-ownserver1", "", "", "srv1-ownserver1").Ok);
        Assert.True(fp.Change("a", "add", "srv1-abcdefgh12", "Peer A", "https://peer.example:28090", null).Ok);
        Assert.False(fp.Change("a", "add", "srv1-abcdefgh12", "", "", null).Ok);
        Assert.True(fp.Change("a", "disable", "srv1-abcdefgh12", "", "", null).Ok);
        var list = fp.List();
        Assert.Single(list);
        Assert.False(list[0].Enabled);
        Assert.Equal("Peer A", list[0].Name);
        Assert.True(fp.Change("a", "remove", "srv1-abcdefgh12", "", "", null).Ok);
        Assert.Empty(fp.List());
        Assert.False(fp.Change("a", "remove", "srv1-abcdefgh12", "", "", null).Ok);
    }

    // ---- security audit fixes: backups admin-only, AutoUpdate validation/locks, webhook (keep) ----
    [Fact]
    public void Backups_Endpoints_AreAdminOnly_AndPermissionIsNotDelegable()
    {
        Assert.DoesNotContain("backups", OperatorPermissions.All);
        Assert.Empty(OperatorPermissions.Normalize(new[] { "backups" }));

        var access = TestOperators.With(new CardServerConfig());
        access.Accounts.Create("op1", "operator-pass-1", OperatorAccount.RoleOperator, OperatorPermissions.All.Concat(new[] { "backups" }));
        Assert.Equal(OperatorAccess.LoginResult.Ok, access.Login(IPAddress.Loopback, "op1", "operator-pass-1", out var opSession));
        var adminSession = TestOperators.AdminSession(access);

        var store = new ServerJsonStore(ServerJson());
        var backups = new ConfigBackupService(store);
        var audit = OperatorAuditLog.InMemory();

        ManagementController Make(string? session)
        {
            var c = new ManagementController(access, audit)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            };
            if (session is not null) c.HttpContext.Request.Headers[OperatorAccess.SessionHeader] = session;
            return c;
        }

        // Non-admin operator is refused on all three backup routes
        var opCtrl = Make(opSession);
        Assert.Equal(403, Assert.IsType<ObjectResult>(opCtrl.Backups(backups).Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(opCtrl.Download(backups)).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(opCtrl.Restore(backups, new ConfigRestoreRequest { Text = "{}" }).Result).StatusCode);

        // Admin is allowed
        var adminCtrl = Make(adminSession);
        Assert.NotNull(adminCtrl.Backups(backups).Value);
        Assert.IsType<FileContentResult>(adminCtrl.Download(backups));
        var res = adminCtrl.Restore(backups, new ConfigRestoreRequest { Text = "{ \"CardServerConfig\": { \"ServerName\": \"Updated\" } }" });
        Assert.True(res.Value?.Success);
    }

    [Fact]
    public async Task AutoUpdate_ValidatesServiceName_LoopbackStatusUrl_AndLocksConfig()
    {
        Assert.True(AutoUpdater.IsValidServiceName("exvs2-mm"));
        Assert.True(AutoUpdater.IsValidServiceName("exvs2_mm.service"));
        Assert.False(AutoUpdater.IsValidServiceName(""));
        Assert.False(AutoUpdater.IsValidServiceName("-force"));
        Assert.False(AutoUpdater.IsValidServiceName("--root=/tmp"));
        Assert.False(AutoUpdater.IsValidServiceName("exvs2 mm"));
        Assert.False(AutoUpdater.IsValidServiceName("exvs2;id"));
        Assert.False(AutoUpdater.IsValidServiceName("a/b"));
        Assert.False(AutoUpdater.IsValidServiceName(new string('a', 129)));

        Assert.True(AutoUpdater.IsAllowedStatusUrl("http://127.0.0.1:28090/status"));
        Assert.True(AutoUpdater.IsAllowedStatusUrl("http://[::1]:28090/status"));
        Assert.True(AutoUpdater.IsAllowedStatusUrl("https://127.0.0.1:28090/status"));
        Assert.False(AutoUpdater.IsAllowedStatusUrl("http://169.254.169.254/latest/meta-data/"));
        Assert.False(AutoUpdater.IsAllowedStatusUrl("http://10.0.0.5:28090/status"));
        Assert.False(AutoUpdater.IsAllowedStatusUrl("http://example.com/status"));
        Assert.False(AutoUpdater.IsAllowedStatusUrl("http://user:pass@127.0.0.1:28090/status"));
        Assert.False(AutoUpdater.IsAllowedStatusUrl("ftp://127.0.0.1:28090/status"));

        Assert.True(ConfigOptions.Locks.ContainsKey("AutoUpdate.ServiceName"));
        Assert.True(ConfigOptions.Locks.ContainsKey("AutoUpdate.FeedUrl"));

        // Backup restore keeps locked AutoUpdate.ServiceName and AutoUpdate.FeedUrl
        var store = new ServerJsonStore(ServerJson());
        var b = new ConfigBackupService(store);
        var r = b.Restore("admin", "{ \"CardServerConfig\": { \"AutoUpdate\": { \"ServiceName\": \"sshd\", \"FeedUrl\": \"https://evil.example/feed\" } } }");
        Assert.True(r.Success, r.Message);
        Assert.Equal("exvs2-mm", store.ReadConfig().AutoUpdate.ServiceName);
        Assert.Equal("https://api.github.com/repos/ServerOmega/exvs2-server/releases", store.ReadConfig().AutoUpdate.FeedUrl);

        // SystemUpdateHost refuses invalid ServiceName and non-loopback StatusUrl directly
        using var host = new SystemUpdateHost(P("update.log"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ServiceAsync("stop", "--help", CancellationToken.None));
        Assert.Null(await host.GetStatusAsync("http://169.254.169.254/status", CancellationToken.None));
    }

    [Fact]
    public void SecuritySettings_KeepWebhookSentinel_PreservesExistingWebhook()
    {
        var sec = new OperatorSecuritySettings(P("sec-keep.json"));
        const string hook = "https://discord.com/api/webhooks/123456789/abcdef-token";
        var s = sec.Get();
        s.DiscordWebhook = hook;
        Assert.Null(sec.Save(s, IPAddress.Loopback));
        Assert.Equal(hook, sec.Get().DiscordWebhook);

        // Saving with "(keep)" keeps the webhook while updating allowlist and alert flags
        var s2 = sec.Get();
        s2.DiscordWebhook = "(keep)";
        s2.OperatorAllowlist = new() { "192.0.2.0/24" };
        s2.AlertRestart = false;
        Assert.Null(sec.Save(s2, IPAddress.Parse("192.0.2.5")));
        var after = sec.Get();
        Assert.Equal(hook, after.DiscordWebhook);
        Assert.Single(after.OperatorAllowlist);
        Assert.False(after.AlertRestart);

        // Invalid webhook URLs are still rejected
        var bad = sec.Get();
        bad.DiscordWebhook = "https://evil.example/api/webhooks/1/2";
        Assert.NotNull(sec.Save(bad, IPAddress.Loopback));
    }

}
