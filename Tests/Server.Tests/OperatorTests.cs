using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ServerInfinite.Controllers.UI;
using ServerInfinite.LmRelay;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;
using Xunit;

namespace Server.Tests;

/// <summary>exvs2-lobbies 2026-11-18: first-run web setup and operator Settings (launcher parity).</summary>
public sealed class ListLogger<T> : ILogger<T>
{
    public List<string> Lines { get; } = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Lines.Add(formatter(state, exception));
}

public class OperatorPasswordTests
{
    [Fact]
    public void Hash_Verifies_IsSalted_AndRejectsWrongOrBroken()
    {
        var a = OperatorPassword.Hash("correct horse", 20_000);
        var b = OperatorPassword.Hash("correct horse", 20_000);
        Assert.NotEqual(a, b);
        Assert.StartsWith("pbkdf2-sha256$20000$", a);
        Assert.DoesNotContain("correct horse", a);
        Assert.True(OperatorPassword.Verify("correct horse", a));
        Assert.False(OperatorPassword.Verify("correct horsE", a));
        Assert.False(OperatorPassword.Verify("", a));
        Assert.False(OperatorPassword.Verify("correct horse", ""));
        Assert.False(OperatorPassword.Verify("correct horse", "plain$text"));
        Assert.False(OperatorPassword.Verify("correct horse", "pbkdf2-sha256$5$AA==$AA=="));
        Assert.False(OperatorPassword.Verify("correct horse", "pbkdf2-sha256$20000$!!$!!"));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("short", false)]
    [InlineData("eightchr", true)]
    public void Problem_ChecksLength(string pw, bool ok) => Assert.Equal(ok, OperatorPassword.Problem(pw) is null);
}

public class OperatorAccessTests
{
    private static (OperatorAccess access, CardServerConfig cfg, Func<DateTime> clock, Action<TimeSpan> advance) Make(string? password = null)
    {
        var cfg = new CardServerConfig();
        if (password is not null) cfg.WebSetup.OperatorPasswordHash = OperatorPassword.Hash(password, 20_000);
        var now = new DateTime(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc);
        Func<DateTime> clock = () => now;
        return (new OperatorAccess(Options.Create(cfg), clock), cfg, clock, d => now += d);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("192.168.1.20", false)]
    [InlineData("10.0.0.5", false)]
    public void Loopback_IsTheOperator_LanIsNot(string ip, bool op)
    {
        var (a, _, _, _) = Make();
        Assert.Equal(op, a.IsOperator(IPAddress.Parse(ip), null));
    }

    [Fact]
    public void LoopbackOff_NeedsThePassword()
    {
        var (a, cfg, _, _) = Make("operator-pw");
        cfg.WebSetup.LoopbackIsOperator = false;
        Assert.False(a.IsOperator(IPAddress.Loopback, null));
        Assert.Equal(OperatorAccess.LoginResult.Ok, a.Login(IPAddress.Loopback, "operator-pw", out var s));
        Assert.True(a.IsOperator(IPAddress.Loopback, s));
    }

    [Fact]
    public void Login_Session_Logout_Expiry_AndLockout()
    {
        var (a, _, _, advance) = Make("operator-pw");
        var lan = IPAddress.Parse("192.168.1.20");
        Assert.Equal(OperatorAccess.LoginResult.Wrong, a.Login(lan, "nope", out var none));
        Assert.Null(none);
        Assert.Equal(OperatorAccess.LoginResult.Ok, a.Login(lan, "operator-pw", out var s));
        Assert.Equal(64, s!.Length);
        Assert.True(a.IsOperator(lan, s));
        Assert.False(a.IsOperator(lan, s + "0"));
        a.Logout(s);
        Assert.False(a.IsOperator(lan, s));

        Assert.Equal(OperatorAccess.LoginResult.Ok, a.Login(lan, "operator-pw", out var s2));
        advance(TimeSpan.FromHours(13));
        Assert.False(a.IsOperator(lan, s2));

        var other = IPAddress.Parse("192.168.1.30");
        for (var i = 0; i < OperatorAccess.MaxFailuresPerMinute; i++) a.Login(other, "bad", out _);
        Assert.Equal(OperatorAccess.LoginResult.TooMany, a.Login(other, "operator-pw", out _));
        Assert.Equal(OperatorAccess.LoginResult.Ok, a.Login(lan, "operator-pw", out _)); // per source
        advance(TimeSpan.FromMinutes(2));
        Assert.Equal(OperatorAccess.LoginResult.Ok, a.Login(other, "operator-pw", out _));
    }

    [Fact]
    public void NoPassword_NoSessions_AndRemovingItEndsThem()
    {
        var (a, cfg, _, _) = Make();
        Assert.Equal(OperatorAccess.LoginResult.NoPassword, a.Login(IPAddress.Parse("192.168.1.20"), "anything", out _));
        cfg.WebSetup.OperatorPasswordHash = OperatorPassword.Hash("operator-pw", 20_000);
        a.Login(IPAddress.Parse("192.168.1.20"), "operator-pw", out var s);
        cfg.WebSetup.OperatorPasswordHash = "";
        Assert.False(a.HasSession(s));
    }
}

public sealed class ServerJsonStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("srvjson-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private string Write(string json, bool bom = true)
    {
        var p = Path.Combine(_dir, "server.json");
        File.WriteAllBytes(p, (bom ? new byte[] { 0xEF, 0xBB, 0xBF } : Array.Empty<byte>()).Concat(Encoding.UTF8.GetBytes(json)).ToArray());
        return p;
    }

    [Fact]
    public void Update_BacksUp_KeepsBomAndOtherKeys()
    {
        var p = Write("{\n  // comment\n  \"CardServerConfig\": { \"ServerName\": \"old\", \"Custom\": { \"Keep\": 5 } },\n  \"Other\": 1\n}");
        var store = new ServerJsonStore(p);
        var r = store.Update(s => s["ServerName"] = "new");
        Assert.True(r.Ok, r.Error);
        var bytes = File.ReadAllBytes(p);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        var root = ServerJsonStore.Parse(Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));
        Assert.Equal("new", root["CardServerConfig"]!["ServerName"]!.GetValue<string>());
        Assert.Equal(5, root["CardServerConfig"]!["Custom"]!["Keep"]!.GetValue<int>());
        Assert.Equal(1, root["Other"]!.GetValue<int>());
        var bak = Assert.Single(store.Backups());
        Assert.Contains("\"old\"", File.ReadAllText(bak));
        Assert.Equal(r.BackupName, Path.GetFileName(bak));
        Assert.Equal("new", r.Config!.ServerName);
    }

    [Fact]
    public void Update_InvalidValue_ChangesNothing()
    {
        var p = Write("{ \"CardServerConfig\": { \"GameConfigurations\": { \"TrainingMinutes\": 12 } } }");
        var before = File.ReadAllBytes(p);
        var r = new ServerJsonStore(p).Update(s => ServerJsonStore.Obj(s, "GameConfigurations")["TrainingMinutes"] = "twelve");
        Assert.False(r.Ok);
        Assert.Equal(before, File.ReadAllBytes(p));
        Assert.Empty(new ServerJsonStore(p).Backups());
    }

    [Fact]
    public void Update_BrokenFile_ChangesNothing()
    {
        var p = Write("{ \"CardServerConfig\": ", bom: false);
        var r = new ServerJsonStore(p).Update(s => s["ServerName"] = "x");
        Assert.False(r.Ok);
        Assert.Contains("not valid JSON", r.Error);
        Assert.Equal("{ \"CardServerConfig\": ", File.ReadAllText(p));
    }

    [Fact]
    public void Backups_ArePruned()
    {
        var p = Write("{ \"CardServerConfig\": { } }", bom: false);
        var t = new DateTime(2026, 11, 18, 9, 0, 0);
        var store = new ServerJsonStore(p, () => t = t.AddSeconds(1));
        for (var i = 0; i < ServerJsonStore.KeepBackups + 5; i++) Assert.True(store.Update(s => s["ServerName"] = "n" + i).Ok);
        Assert.Equal(ServerJsonStore.KeepBackups, store.Backups().Count);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(store.Backups()[0]));
    }

    [Fact]
    public void ShippedServerJson_HasTheNewKeys_AndBinds()
    {
        var shipped = Path.Combine(RepoRoot(), "Server-Infinite", "Configurations", "server.json");
        var cfg = ServerJsonStore.Bind(File.ReadAllText(shipped).TrimStart('\uFEFF'))!;
        Assert.False(cfg.WebSetup.Completed);
        Assert.True(cfg.WebSetup.LoopbackIsOperator);
        Assert.Equal("", cfg.WebSetup.OperatorPasswordHash);
        Assert.Equal("", cfg.ServerName);
    }

    public static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "Server-Infinite"))) d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }
}

public sealed class OperatorSettingsServiceTests : IDisposable
{
    private const string Secret = "TagSecret-Value-123456";
    private readonly string _dir = Directory.CreateTempSubdirectory("opsettings-").FullName;
    private readonly string _path;
    private readonly CardServerConfig _live;
    private readonly OperatorAccess _access;
    private readonly ServerBrowserService _browser;
    private readonly ListLogger<OperatorSettingsService> _log = new();
    private readonly OperatorSettingsService _svc;

    public OperatorSettingsServiceTests()
    {
        _path = Path.Combine(_dir, "server.json");
        File.Copy(Path.Combine(ServerJsonStoreTests.RepoRoot(), "Server-Infinite", "Configurations", "server.json"), _path);
        var store = new ServerJsonStore(_path);
        _live = store.ReadConfig();
        _access = new OperatorAccess(Options.Create(_live));
        _browser = new ServerBrowserService(new HttpClient(), _live.LmBrowser.ServerBrowser, null);
        _svc = new OperatorSettingsService(store, Options.Create(_live), _access, new NotBuiltImageLabeler(), _log, _browser);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private CardServerConfig File_() => new ServerJsonStore(_path).ReadConfig();
    private string AllText() => string.Join("\n", Directory.GetFiles(_dir).Where(f => !f.Contains(".bak-web-")).Select(File.ReadAllText));

    [Fact]
    public void RegionCode_IsLive_Validated_AndPartOfTheNameStep()
    {
        var v = _svc.View(true);
        Assert.Equal("", v.RegionCode);                                     // never set automatically
        Assert.Contains(v.Regions, r => r.Code == "NA");
        Assert.Contains(v.Regions, r => r.Code == "EU");
        var r = _svc.Save(new OperatorSettingsRequest { RegionCode = "eu" }, true);
        Assert.True(r.Success, string.Join(" ", r.Messages));
        Assert.Equal("EU", _live.RegionCode);
        Assert.Equal("EU", File_().RegionCode);
        Assert.Contains("Region", r.Applied);
        Assert.False(_svc.Save(new OperatorSettingsRequest { RegionCode = "Mars" }, true).Success);
        Assert.Equal("EU", _live.RegionCode);
        Assert.True(_svc.Save(new OperatorSettingsRequest { RegionCode = "" }, true).Success);   // clear
        Assert.Equal("", File_().RegionCode);
        Assert.True(_svc.SetupStep(new OperatorSetupStepRequest { Step = "name", ServerName = "Home", RegionCode = "JP" }, true).Success);
        Assert.Equal("JP", File_().RegionCode);
        Assert.Equal("Home", File_().ServerName);
    }

    [Fact]
    public void Region_suggestion_comes_from_the_room_time_zone()
    {
        var store = new ServerJsonStore(_path);
        store.Update(s => ServerJsonStore.Obj(s, "CustomRooms")["TimeZone"] = "Europe/Paris");
        var v = _svc.View(true);
        Assert.Equal("EU", v.RegionSuggestion);
        Assert.Equal("roomTimeZone", v.RegionSuggestionSource);
        Assert.Equal("", v.RegionCode);                                     // the owner confirms; nothing saved
    }

    [Fact]
    public void ServerName_IsLive_AndValidated()
    {
        var r = _svc.Save(new OperatorSettingsRequest { ServerName = "  Omega's Arcade  " }, true);
        Assert.True(r.Success, string.Join(" ", r.Messages));
        Assert.Equal("Omega's Arcade", _live.ServerName);
        Assert.Equal("Omega's Arcade", File_().ServerName);
        Assert.Contains("Server name", r.Applied);
        Assert.Empty(r.RestartNeeded);
        Assert.NotNull(r.Backup);
        Assert.Equal("Omega's Arcade", _svc.Status(IPAddress.Parse("192.168.1.9"), null).ServerName);
        Assert.Equal(ServerInfinite.Matchmaking.BuildInfo.Version, _svc.Status(IPAddress.Parse("192.168.1.9"), null).ServerVersion);
        Assert.False(_svc.Save(new OperatorSettingsRequest { ServerName = new string('x', 41) }, true).Success);
        Assert.False(_svc.Save(new OperatorSettingsRequest { ServerName = "<script>" }, true).Success);
        Assert.Equal("Omega's Arcade", _live.ServerName);
    }

    [Theory]
    [InlineData("mm.example.org", "http://mm.example.org:28090/match", "mm.example.org")]
    [InlineData("mm.example.org:28100", "http://mm.example.org:28100/match", "mm.example.org")]
    [InlineData("http://203.0.113.7:28090/status", "http://203.0.113.7:28090/match", "203.0.113.7")]
    [InlineData("https://mm.example.org/match", "https://mm.example.org:28090/match", "mm.example.org")]
    [InlineData("127.0.0.1:28090", "http://127.0.0.1:28090/match", null)]
    public void MatchUrl_IsNormalized(string input, string url, string? stun)
    {
        Assert.True(OperatorSettingsService.TryMatchUrl(input, out var u, out var s, out _));
        Assert.Equal(url, u);
        Assert.Equal(stun, s);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ftp://x/match")]
    [InlineData("not a url")]
    public void MatchUrl_Bad_IsRefused(string input) => Assert.False(OperatorSettingsService.TryMatchUrl(input, out _, out _, out _));

    [Fact]
    public void Matchmaker_Custom_SavesUrlStunEnabled_NeedsRestart_ThenBuiltin()
    {
        _live.OnlineMatching.Enabled = false;
        var r = _svc.Save(new OperatorSettingsRequest { MatchUrl = "mm.example.org" }, true);
        Assert.True(r.Success, string.Join(" ", r.Messages));
        var f = File_();
        Assert.Equal("http://mm.example.org:28090/match", f.OnlineMatching.MatchUrl);
        Assert.Equal("mm.example.org", f.OnlineMatching.StunHost);
        Assert.True(f.OnlineMatching.Enabled);
        Assert.Equal(new[] { OperatorSettingsService.RMatchmaker }, r.RestartNeeded);
        Assert.Equal("", _live.OnlineMatching.MatchUrl ?? ""); // not applied live: the matchmaking clients are built at startup

        var b = _svc.Save(new OperatorSettingsRequest { MatchUrl = "" }, true);
        Assert.True(b.Success);
        Assert.Equal("", File_().OnlineMatching.MatchUrl);
        Assert.True(b.Settings!.MatchIsBuiltin);
        Assert.Contains("28080", string.Join(" ", _svc.Save(new OperatorSettingsRequest { MatchUrl = "mm.example.org:28080" }, true).Messages));
        Assert.False(_svc.Save(new OperatorSettingsRequest { MatchUrl = "ftp://x" }, true).Success);
    }

    [Fact]
    public void Matchmaker_FromTheBrowserList()
    {
        Assert.True(_svc.Servers(new OperatorServerListRequest { Op = "add", Name = "LA (Los Angeles)", Url = "http://mm.example.org:28090" }, true).Success);
        var r = _svc.Save(new OperatorSettingsRequest { MatchServerName = "la (los angeles)" }, true);
        Assert.True(r.Success, string.Join(" ", r.Messages));
        Assert.Equal("http://mm.example.org:28090/match", File_().OnlineMatching.MatchUrl);
        Assert.Equal("LA (Los Angeles)", r.Settings!.MatchServerName);
        Assert.Contains(_browser.Targets, x => x.Name == "LA (Los Angeles)" && x.InUse);
        Assert.False(_svc.Save(new OperatorSettingsRequest { MatchServerName = "Nowhere" }, true).Success);
    }

    [Fact]
    public void TagSecret_IsWriteOnly_NeverReturnedOrLogged()
    {
        var r = _svc.Save(new OperatorSettingsRequest { TagSecret = "  " + Secret + "  " }, true);
        Assert.True(r.Success, string.Join(" ", r.Messages));
        Assert.Equal(Secret, File_().OnlineTag.TagSecret);
        Assert.Equal(Secret, _live.OnlineTag.TagSecret); // applied live; no restart
        Assert.True(r.Settings!.TagSecretSet);
        Assert.DoesNotContain(OperatorSettingsService.RTagSecret, r.RestartNeeded);
        var json = JsonSerializer.Serialize(r) + JsonSerializer.Serialize(_svc.View(true)) + JsonSerializer.Serialize(_svc.Status(IPAddress.Loopback, null));
        Assert.DoesNotContain(Secret, json);
        Assert.DoesNotContain(Secret, string.Join("\n", _log.Lines));
        Assert.False(_svc.Save(new OperatorSettingsRequest { TagSecret = "short" }, true).Success);
        Assert.False(_svc.Save(new OperatorSettingsRequest { TagSecret = "line\nbreak-secret" }, true).Success);

        var c = _svc.Save(new OperatorSettingsRequest { ClearTagSecret = true }, true);
        Assert.True(c.Success);
        Assert.Equal("", File_().OnlineTag.TagSecret);
        Assert.Equal("", _live.OnlineTag.TagSecret);
        Assert.False(c.Settings!.TagSecretSet);
        Assert.DoesNotContain(_svc.View(true).Servers, o => o.TagSecretSet);
    }

    [Fact]
    public void UseServer_SwitchesListedAndUnlisted_InUseFollowsSaved()
    {
        Assert.True(_svc.Servers(new OperatorServerListRequest { Op = "add", Name = "Pacific Hub", Url = "http://la.example.org:28090" }, true).Success);
        var use = _svc.UseServer(new OperatorUseServerRequest { Name = "Pacific Hub" }, true);
        Assert.True(use.Success, string.Join(" ", use.Messages));
        Assert.Equal("http://la.example.org:28090/match", File_().OnlineMatching.MatchUrl);
        Assert.Equal("Pacific Hub", use.Settings!.MatchServerName);
        Assert.Contains(OperatorSettingsService.RMatchmaker, use.RestartNeeded);
        Assert.Contains(_browser.Targets, x => x.Name == "Pacific Hub" && x.InUse);
        Assert.Contains("No online tag secret", string.Join(" ", use.Messages));

        var mine = _svc.UseServer(new OperatorUseServerRequest { Name = "Taiwan Test", Url = "http://tw.example.org:28090", Region = "TW" }, true);
        Assert.True(mine.Success, string.Join(" ", mine.Messages));
        Assert.Equal("http://tw.example.org:28090/match", File_().OnlineMatching.MatchUrl);
        Assert.Equal("Taiwan Test", mine.Settings!.MatchServerName);
        Assert.Contains(mine.Settings.Servers, s => s.Name == "Taiwan Test" && s.Region == "TW");
        Assert.Contains(_browser.Targets, x => x.Name == "Taiwan Test" && x.InUse);
        Assert.Contains(use.Settings.Servers, s => s.Name == "Pacific Hub"); // still listed
        Assert.False(_svc.UseServer(new OperatorUseServerRequest { Name = "Missing" }, true).Success);
        Assert.False(_svc.UseServer(new OperatorUseServerRequest { Url = "ftp://x" }, true).Success);
    }

    [Fact]
    public void TagSecret_IsStoredPerMatchmaker_RestoredOnSwitchBack_NeverReturned()
    {
        const string laSecret = "LA-TagSecret-Value-123456";
        const string twSecret = "TW-TagSecret-Value-654321";
        Assert.True(_svc.Servers(new OperatorServerListRequest { Op = "add", Name = "LA", Url = "http://la.example.org:28090" }, true).Success);
        Assert.True(_svc.Servers(new OperatorServerListRequest { Op = "add", Name = "TW", Url = "http://tw.example.org:28090" }, true).Success);
        Assert.True(_svc.Save(new OperatorSettingsRequest { MatchServerName = "LA", TagSecret = laSecret }, true).Success);
        Assert.Equal(laSecret, File_().OnlineTag.TagSecret);

        // Secret for TW while LA is still the active matchmaker: stored only for TW.
        var stored = _svc.Save(new OperatorSettingsRequest { TagSecretServerName = "TW", TagSecret = twSecret }, true);
        Assert.True(stored.Success, string.Join(" ", stored.Messages));
        Assert.Equal(laSecret, File_().OnlineTag.TagSecret);
        Assert.Equal(laSecret, _live.OnlineTag.TagSecret); // storing a secret for TW does not change the live active secret
        var view = stored.Settings!;
        Assert.Contains(view.Servers, s => s.Name == "LA" && s.TagSecretSet);
        Assert.Contains(view.Servers, s => s.Name == "TW" && s.TagSecretSet);
        Assert.Contains("http://tw.example.org:28090", view.TagSecretOrigins);
        Assert.DoesNotContain(laSecret, JsonSerializer.Serialize(view) + JsonSerializer.Serialize(stored));
        Assert.DoesNotContain(twSecret, JsonSerializer.Serialize(view) + string.Join("\n", _log.Lines));

        var toTw = _svc.UseServer(new OperatorUseServerRequest { Name = "TW" }, true);
        Assert.True(toTw.Success, string.Join(" ", toTw.Messages));
        Assert.Equal(twSecret, File_().OnlineTag.TagSecret);
        Assert.Equal("TW", toTw.Settings!.MatchServerName);
        Assert.Contains(OperatorSettingsService.RMatchmaker, toTw.RestartNeeded);
        Assert.DoesNotContain(OperatorSettingsService.RTagSecret, toTw.RestartNeeded);
        Assert.Equal(twSecret, _live.OnlineTag.TagSecret);
        Assert.Contains("stored online tag secret", string.Join(" ", toTw.Messages));
        Assert.DoesNotContain(twSecret, JsonSerializer.Serialize(toTw));

        var back = _svc.UseServer(new OperatorUseServerRequest { Name = "LA" }, true);
        Assert.True(back.Success);
        Assert.Equal(laSecret, File_().OnlineTag.TagSecret);
        Assert.Equal("LA", back.Settings!.MatchServerName);

        var cleared = _svc.Save(new OperatorSettingsRequest { TagSecretServerName = "LA", ClearTagSecret = true }, true);
        Assert.True(cleared.Success);
        Assert.Equal("", File_().OnlineTag.TagSecret);
        Assert.False(cleared.Settings!.Servers.First(s => s.Name == "LA").TagSecretSet);
        Assert.True(cleared.Settings.Servers.First(s => s.Name == "TW").TagSecretSet);

        // Logging never includes either secret.
        var logs = string.Join("\n", _log.Lines);
        Assert.DoesNotContain(laSecret, logs);
        Assert.DoesNotContain(twSecret, logs);
    }

    [Fact]
    public void Password_SetChangeRemove_RulesAndHashOnly()
    {
        var r = _svc.Save(new OperatorSettingsRequest { NewPassword = "first-password" }, true);
        Assert.True(r.Success, string.Join(" ", r.Messages));
        Assert.True(_access.PasswordSet);
        Assert.DoesNotContain("first-password", AllText());
        Assert.True(OperatorPassword.Verify("first-password", File_().WebSetup.OperatorPasswordHash));
        Assert.DoesNotContain("pbkdf2", JsonSerializer.Serialize(r));

        // From another device: the current password is needed to change or remove it.
        Assert.False(_svc.Save(new OperatorSettingsRequest { NewPassword = "second-password" }, false).Success);
        Assert.False(_svc.Save(new OperatorSettingsRequest { NewPassword = "second-password", CurrentPassword = "wrong-one" }, false).Success);
        _access.Login(IPAddress.Parse("192.168.1.20"), "first-password", out var session);
        Assert.True(_svc.Save(new OperatorSettingsRequest { NewPassword = "second-password", CurrentPassword = "first-password" }, false).Success);
        Assert.False(_access.HasSession(session)); // a change signs everyone out
        Assert.False(_svc.Save(new OperatorSettingsRequest { NewPassword = "tiny" }, true).Success);

        Assert.True(_svc.Save(new OperatorSettingsRequest { RemovePassword = true }, true).Success); // this PC needs no current password
        Assert.False(_access.PasswordSet);
        Assert.Equal("", File_().WebSetup.OperatorPasswordHash);
    }

    [Fact]
    public void LoopbackOff_NeedsAPassword_SoNobodyIsLockedOut()
    {
        Assert.False(_svc.Save(new OperatorSettingsRequest { LoopbackIsOperator = false }, true).Success);
        Assert.True(_svc.Save(new OperatorSettingsRequest { NewPassword = "operator-pass" }, true).Success);
        Assert.True(_svc.Save(new OperatorSettingsRequest { LoopbackIsOperator = false }, true).Success);
        Assert.False(_access.IsOperator(IPAddress.Loopback, null));
        Assert.False(_svc.Save(new OperatorSettingsRequest { RemovePassword = true, CurrentPassword = "operator-pass" }, false).Success);
    }

    [Fact]
    public void GameSettings_AreLive_AndBounded()
    {
        var r = _svc.Save(new OperatorSettingsRequest
        {
            TrainingMinutes = 20, Fes = new() { ["monday"] = "ScoreBattle", ["Sunday"] = "oneonone3000" }, ThresholdDelayedRtt = 250, ThresholdDelayedFrame = 6,
        }, true);
        Assert.True(r.Success, string.Join(" ", r.Messages));
        Assert.Equal(20u, _live.GameConfigurations.TrainingMinutes);
        Assert.Equal(ServerInfinite.Common.Enum.FesType.ScoreBattle, _live.GameConfigurations.FesConfigurations.MondayType);
        Assert.Equal(ServerInfinite.Common.Enum.FesType.OneOnOne3000, _live.GameConfigurations.FesConfigurations.SundayType);
        Assert.Equal(250u, _live.LoadBlackList.ThresholdDelayedRtt);
        var f = File_();
        Assert.Equal(20u, f.GameConfigurations.TrainingMinutes);
        Assert.Equal(ServerInfinite.Common.Enum.FesType.OneOnOne3000, f.GameConfigurations.FesConfigurations.SundayType);
        Assert.Contains("\"OneOnOne3000\"", File.ReadAllText(_path));
        Assert.Empty(r.RestartNeeded);
        Assert.Equal("ScoreBattle", r.Settings!.Game.Fes["Monday"]);

        Assert.False(_svc.Save(new OperatorSettingsRequest { TrainingMinutes = 61 }, true).Success);
        Assert.False(_svc.Save(new OperatorSettingsRequest { Fes = new() { ["Monday"] = "5" } }, true).Success);
        Assert.False(_svc.Save(new OperatorSettingsRequest { Fes = new() { ["Funday"] = "ScoreBattle" } }, true).Success);
        Assert.False(_svc.Save(new OperatorSettingsRequest { ThresholdDelayedRtt = 10 }, true).Success);
        Assert.False(_svc.Save(new OperatorSettingsRequest { ThresholdDelayedFrame = 0 }, true).Success);
        Assert.Equal(20u, _live.GameConfigurations.TrainingMinutes);
    }

    [Fact]
    public async Task Images_FolderMustExist_ScanCounts_LabelerIsAStub()
    {
        Assert.False(_svc.Save(new OperatorSettingsRequest { ImagesFolder = Path.Combine(_dir, "missing") }, true).Success);
        Assert.False(_svc.Save(new OperatorSettingsRequest { ImagesFolder = "relative/images" }, true).Success);
        var img = Directory.CreateDirectory(Path.Combine(_dir, "images", "suits")).Parent!.FullName;
        File.WriteAllText(Path.Combine(img, "a.png"), "x");
        File.WriteAllText(Path.Combine(img, "suits", "b.webp"), "x");
        File.WriteAllText(Path.Combine(img, "notes.txt"), "x");
        Assert.True(_svc.Save(new OperatorSettingsRequest { ImagesFolder = img }, true).Success);
        Assert.Equal(img, _live.WebSetup.ImagesFolder);
        var scan = _svc.ScanImages(null);
        Assert.True(scan.Success);
        Assert.Equal(2, scan.Images);
        Assert.Equal(2, scan.Folders);
        var label = await _svc.RunLabelerAsync(default);
        Assert.False(label.Success);
        Assert.Equal("NotBuilt", label.Status);
        Assert.False(_svc.View(true).LabelerAvailable);
    }

    [Fact]
    public void ConnFilter_SavesValidatesAndNeedsRestart()
    {
        var v = _svc.View(true).ConnFilter;
        Assert.False(v.Enabled);
        Assert.Equal(new List<double> { 60, 120 }, v.WidenSteps);
        Assert.False(_svc.Save(new OperatorSettingsRequest { ConnFilter = new OperatorConnFilterSettings { WidenSteps = new() { 120, 60 } } }, true).Success);
        Assert.False(_svc.Save(new OperatorSettingsRequest { ConnFilter = new OperatorConnFilterSettings { Rtt5Ms = 90 } }, true).Success);
        var ok = _svc.Save(new OperatorSettingsRequest
        {
            ConnFilter = new OperatorConnFilterSettings { Enabled = true, BarsFilterEnabled = true, WidenSteps = new() { 45, 90, 150 }, MaxPairRttMs = 220,
                PingTiebreak = false, PingTiebreakBucketMs = 30, PingTiebreakMaxWaitSeconds = 45,
                PingAwarePairing = true, PingAwareStartMs = 100, PingAwareRelaxMsPerSecond = 5, PingAwareMaxMs = 240, PingAwareMaxWaitSeconds = 60 },
        }, true);
        Assert.True(ok.Success);
        Assert.Contains(OperatorSettingsService.RConnFilter, ok.RestartNeeded);
        var f = File_();
        Assert.True(f.ConnectionFilter.Enabled);
        Assert.True(f.ConnectionFilter.Bars.FilterEnabled);
        Assert.Equal(new double[] { 45, 90, 150 }, f.ConnectionFilter.Steps());
        Assert.Equal(220, f.ConnectionFilter.MaxPairRttMs);
        Assert.Equal((false, 30.0, 45.0), (f.ConnectionFilter.PingTiebreak, f.ConnectionFilter.PingTiebreakBucketMs, f.ConnectionFilter.PingTiebreakMaxWaitSeconds));
        Assert.True(f.ConnectionFilter.PingAwarePairing);
        Assert.Equal((100.0, 5.0, 240.0, 60.0), (f.ConnectionFilter.PingAwareStartMs, f.ConnectionFilter.PingAwareRelaxMsPerSecond, f.ConnectionFilter.PingAwareMaxMs, f.ConnectionFilter.PingAwareMaxWaitSeconds));
        // empty = never widen (saved as [0], not the default)
        Assert.True(_svc.Save(new OperatorSettingsRequest { ConnFilter = new OperatorConnFilterSettings { Enabled = true, WidenSteps = new() } }, true).Success);
        Assert.Empty(File_().ConnectionFilter.Steps());
        Assert.True(_svc.SetupStep(new OperatorSetupStepRequest { Step = "connfilter", Skip = true }, true).Success);
        Assert.Contains("connfilter", File_().WebSetup.StepsDone);
    }

    [Fact]
    public void Setup_StepsSkipSaveFinish()
    {
        Assert.False(_svc.SetupCompleted);
        Assert.True(_svc.SetupStep(new OperatorSetupStepRequest { Step = "name", ServerName = "Home" }, true).Success);
        Assert.True(_svc.SetupStep(new OperatorSetupStepRequest { Step = "matchmaking", Skip = true }, true).Success);
        Assert.False(_svc.SetupStep(new OperatorSetupStepRequest { Step = "tagsecret" }, true).Success);
        var t = _svc.SetupStep(new OperatorSetupStepRequest { Step = "tagsecret", TagSecret = Secret, ServerName = "IGNORED" }, true);
        Assert.True(t.Success);
        Assert.Equal("Home", _live.ServerName); // only the step's own field is used
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(t));
        Assert.True(_svc.SetupStep(new OperatorSetupStepRequest { Step = "images", Skip = true }, true).Success);
        Assert.True(_svc.SetupStep(new OperatorSetupStepRequest { Step = "password", Skip = true }, true).Success);
        Assert.False(_svc.SetupStep(new OperatorSetupStepRequest { Step = "bogus" }, true).Success);
        var f = File_();
        Assert.Equal(new[] { "name", "matchmaking", "tagsecret", "images", "password" }, f.WebSetup.StepsDone);
        Assert.False(f.WebSetup.Completed);
        var fin = _svc.SetupStep(new OperatorSetupStepRequest { Step = "finish" }, true);
        Assert.True(fin.Success);
        Assert.True(_live.WebSetup.Completed);
        Assert.True(File_().WebSetup.Completed);
        // Re-doing a step doesn't duplicate it.
        _svc.SetupStep(new OperatorSetupStepRequest { Step = "name", ServerName = "Home 2" }, true);
        Assert.Single(File_().WebSetup.StepsDone, "name");
    }

    [Fact]
    public void Servers_AddRenameUpdateRemove_LiveInTheBrowser()
    {
        Assert.True(_svc.Servers(new OperatorServerListRequest { Op = "add", Name = "EU", Url = "eu.example.org:28090" }, true).Success);
        Assert.Contains(_browser.Targets, t => t.Name == "EU");
        Assert.False(_svc.Servers(new OperatorServerListRequest { Op = "add", Name = "eu", Url = "x.example.org" }, true).Success);
        Assert.False(_svc.Servers(new OperatorServerListRequest { Op = "add", Name = "Bad", Url = "ftp://x" }, true).Success);
        Assert.False(_svc.Servers(new OperatorServerListRequest { Op = "add", Name = "", Url = "x.example.org" }, true).Success);
        Assert.True(_svc.Servers(new OperatorServerListRequest { Op = "add", Name = "LA", Url = "la.example.org:28090" }, true).Success);
        Assert.False(_svc.Servers(new OperatorServerListRequest { Op = "update", Name = "EU", NewName = "la" }, true).Success);
        var u = _svc.Servers(new OperatorServerListRequest { Op = "update", Name = "EU", NewName = "Europe", Url = "eu2.example.org:28090" }, true);
        Assert.True(u.Success);
        Assert.Contains(_browser.Targets, t => t.Name == "Europe" && t.StatusUri!.Host == "eu2.example.org");
        Assert.True(_svc.Servers(new OperatorServerListRequest { Op = "remove", Name = "LA" }, true).Success);
        Assert.False(_svc.Servers(new OperatorServerListRequest { Op = "remove", Name = "LA" }, true).Success);
        Assert.Equal(new[] { "Europe" }, File_().LmBrowser.ServerBrowser.Servers.Select(s => s.Name));
        Assert.Equal(new[] { "Europe" }, _live.LmBrowser.ServerBrowser.Servers.Select(s => s.Name));
    }

    [Fact]
    public void EveryWrite_MakesABackup()
    {
        _svc.Save(new OperatorSettingsRequest { ServerName = "A" }, true);
        _svc.Save(new OperatorSettingsRequest { ServerName = "B" }, true);
        Assert.Equal(2, new ServerJsonStore(_path).Backups().Count);
    }

    [Fact]
    public void SetupStep_IsOneWrite_OneBackup()
    {
        Assert.True(_svc.SetupStep(new OperatorSetupStepRequest { Step = "name", ServerName = "One" }, true).Success);
        Assert.Single(new ServerJsonStore(_path).Backups());
        Assert.True(_svc.SetupStep(new OperatorSetupStepRequest { Step = "images", Skip = true }, true).Success);
        Assert.Equal(2, new ServerJsonStore(_path).Backups().Count);
        var ws = File_().WebSetup;
        Assert.Equal(new[] { "name", "images" }, ws.StepsDone);
        Assert.Equal("One", File_().ServerName);
    }

    [Fact]
    public void NewSharedSecret_Is32BytesUrlSafeBase64_AndUnique()
    {
        var secrets = Enumerable.Range(0, 40).Select(_ => OperatorSettingsService.NewSharedSecret()).ToList();
        Assert.Equal(secrets.Count, secrets.Distinct().Count());
        foreach (var s in secrets)
        {
            Assert.Matches("^[A-Za-z0-9_-]+$", s);
            Assert.InRange(s.Length, 43, 44); // 32 bytes, no padding
            var padded = s + new string('=', (4 - s.Length % 4) % 4);
            var bytes = Convert.FromBase64String(padded.Replace('-', '+').Replace('_', '/'));
            Assert.True(bytes.Length >= 32, s);
        }
    }

    [Fact]
    public void GenerateTagSecret_WritesLiveSecretOnce_NeverLogsIt()
    {
        Assert.True(_svc.View(true).CanGenerateTagSecret);
        var outbound = new OutboundTagSecret();
        var http = new HttpClient();
        outbound.Track(http);
        var svc = NewService(outbound);
        var r = svc.GenerateTagSecret(true);
        Assert.True(r.Success, string.Join(" ", r.Messages));
        var secret = r.TagSecret!;
        Assert.False(string.IsNullOrEmpty(secret));
        Assert.Matches("^[A-Za-z0-9_-]+$", secret);
        Assert.True(secret.Length >= 43);
        Assert.Equal(secret, File_().OnlineTag.TagSecret);
        Assert.Equal(secret, _live.OnlineTag.TagSecret);
        Assert.True(r.Settings!.TagSecretSet);
        Assert.True(r.Settings.CanGenerateTagSecret);
        Assert.Empty(r.RestartNeeded);
        Assert.Contains("Online tag secret", r.Applied);
        Assert.Equal(secret, http.DefaultRequestHeaders.GetValues("X-Tag-Secret").Single());

        // The value is only in TagSecret; Settings, messages and logs never include it.
        r.TagSecret = null;
        var json = JsonSerializer.Serialize(r) + JsonSerializer.Serialize(svc.View(true)) + JsonSerializer.Serialize(svc.Status(IPAddress.Loopback, null));
        Assert.DoesNotContain(secret, json);
        Assert.DoesNotContain(secret, string.Join("\n", _log.Lines));

        // A second generate replaces it; the old one stops working in the live config.
        var r2 = svc.GenerateTagSecret(true);
        Assert.True(r2.Success);
        Assert.NotEqual(secret, r2.TagSecret);
        Assert.Equal(r2.TagSecret, _live.OnlineTag.TagSecret);
        Assert.Equal(r2.TagSecret, File_().OnlineTag.TagSecret);
        Assert.DoesNotContain(secret, File_().OnlineTag.TagSecrets?.Select(e => e.Secret) ?? Array.Empty<string>());
    }

    [Fact]
    public void GenerateTagSecret_RefusesEnvironmentVariable_AndLeavesFileUnchanged()
    {
        var before = File_().OnlineTag.TagSecret ?? "";
        _svc.TagSecretEnvReader = _ => "env-secret-value-not-written";
        Assert.False(_svc.View(true).CanGenerateTagSecret);
        var r = _svc.GenerateTagSecret(true);
        Assert.False(r.Success);
        Assert.Equal("FromEnvironment", r.Status);
        Assert.Contains(OperatorSettingsService.TagSecretEnvVar, string.Join(" ", r.Messages));
        Assert.Null(r.TagSecret);
        Assert.Equal(before, File_().OnlineTag.TagSecret ?? "");
        Assert.DoesNotContain("env-secret-value-not-written", string.Join("\n", _log.Lines));
        Assert.DoesNotContain("env-secret-value-not-written", JsonSerializer.Serialize(r));
    }

    [Fact]
    public void GenerateTagSecret_RefusesWhenUsingARemoteMatchmaker()
    {
        Assert.True(_svc.Save(new OperatorSettingsRequest { MatchUrl = "mm.example.org" }, true).Success);
        Assert.False(_svc.View(true).CanGenerateTagSecret);
        var before = File_().OnlineTag.TagSecret ?? "";
        var r = _svc.GenerateTagSecret(true);
        Assert.False(r.Success);
        Assert.Equal("NotBuiltin", r.Status);
        Assert.Null(r.TagSecret);
        Assert.Equal(before, File_().OnlineTag.TagSecret ?? "");
        Assert.Contains("paste it here", string.Join(" ", r.Messages), StringComparison.OrdinalIgnoreCase);
    }

    private OperatorSettingsService NewService(OutboundTagSecret outbound)
    {
        var store = new ServerJsonStore(_path);
        return new OperatorSettingsService(store, Options.Create(_live), _access, new NotBuiltImageLabeler(), _log, _browser, outbound);
    }

}

public sealed class OperatorControllerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("opctl-").FullName;
    private readonly OperatorAccess _access;
    private readonly OperatorSettingsService _svc;

    public OperatorControllerTests()
    {
        var path = Path.Combine(_dir, "server.json");
        File.Copy(Path.Combine(ServerJsonStoreTests.RepoRoot(), "Server-Infinite", "Configurations", "server.json"), path);
        var store = new ServerJsonStore(path);
        var live = store.ReadConfig();
        live.WebSetup.OperatorPasswordHash = OperatorPassword.Hash("operator-pass", 20_000);
        _access = new OperatorAccess(Options.Create(live));
        _svc = new OperatorSettingsService(store, Options.Create(live), _access, new NotBuiltImageLabeler(), new ListLogger<OperatorSettingsService>());
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private OperatorController Ctl(string ip, string? session = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        if (session is not null) ctx.Request.Headers[OperatorAccess.SessionHeader] = session;
        return new OperatorController(_access, _svc) { ControllerContext = new ControllerContext { HttpContext = ctx } };
    }

    private static int Code<T>(ActionResult<T> r) => r.Result is ObjectResult o ? o.StatusCode ?? 200 : 200;
    private static T? Body<T>(ActionResult<T> r) where T : class => r.Value ?? (r.Result as ObjectResult)?.Value as T;
    private static OperatorStatusResponse? Body(ActionResult<OperatorStatusResponse> r) => Body<OperatorStatusResponse>(r);

    [Fact]
    public async Task Lan_WithoutSession_IsRefusedEverywhere_PublicStatusHasNoValues()
    {
        var c = Ctl("192.168.1.50");
        Assert.Equal(403, Code(c.Settings()));
        Assert.Equal(403, Code(c.Save(new OperatorSettingsRequest { ServerName = "x" })));
        Assert.Equal(403, Code(c.Setup(new OperatorSetupStepRequest { Step = "finish" })));
        Assert.Equal(403, Code(c.Servers(new OperatorServerListRequest { Op = "add", Name = "x", Url = "x.example.org" })));
        Assert.Equal(403, Code(c.Scan(new OperatorImagesRequest())));
        Assert.Equal(403, Code(await c.Label(default)));
        Assert.Equal(403, Code(c.GenerateTagSecret()));
        Assert.Null(Body<OperatorGenerateTagSecretResponse>(c.GenerateTagSecret())?.TagSecret);
        var status = c.Status();
        Assert.Equal(403, Code(status));
        var st = Body(status)!;
        Assert.False(st.IsOperator);
        Assert.True(st.PasswordSet);
        Assert.Equal("", st.ServerName);
        Assert.Equal("", st.ServerVersion);
        Assert.False(st.SetupCompleted);
    }

    [Fact]
    public void Loopback_AndPasswordSession_AreAllowed()
    {
        Assert.Equal(403, Code(Ctl("127.0.0.1").Settings()));
        var unsigned = Body(Ctl("127.0.0.1").Status())!;
        Assert.False(unsigned.IsOperator);
        Assert.Equal("", unsigned.ServerName);
        var login = Ctl("192.168.1.50").Login(new OperatorLoginRequest { Password = "operator-pass" }).Value!;
        Assert.True(login.Success);
        var c = Ctl("192.168.1.50", login.Session);
        Assert.True(c.Status().Value!.IsOperator);
        Assert.False(c.Status().Value!.IsLoopback);
        var save = c.Save(new OperatorSettingsRequest { ServerName = "Remote" }).Value!;
        Assert.True(save.Success);
        Assert.Equal("Wrong", Ctl("192.168.1.50").Login(new OperatorLoginRequest { Password = "nope" }).Value!.Status);
    }

    [Fact]
    public void GenerateTagSecret_IsOperatorOnly_ReturnsSecretOnceOnSuccess()
    {
        var denied = Ctl("192.168.1.50").GenerateTagSecret();
        Assert.Equal(403, Code(denied));
        var deniedBody = Body<OperatorGenerateTagSecretResponse>(denied);
        Assert.NotNull(deniedBody);
        Assert.False(deniedBody!.Success);
        Assert.Equal("NotOperator", deniedBody.Status);
        Assert.Null(deniedBody.TagSecret);

        var session = Ctl("127.0.0.1").Login(new OperatorLoginRequest { Password = "operator-pass" }).Value!.Session;
        var ok = Ctl("127.0.0.1", session).GenerateTagSecret();
        Assert.Equal(200, Code(ok));
        var body = ok.Value ?? Body<OperatorGenerateTagSecretResponse>(ok);
        Assert.NotNull(body);
        Assert.True(body!.Success, string.Join(" ", body.Messages));
        Assert.False(string.IsNullOrEmpty(body.TagSecret));
        Assert.DoesNotContain(body.TagSecret!, JsonSerializer.Serialize(body.Settings));
        Assert.True(body.Settings!.TagSecretSet);
        Assert.Empty(body.RestartNeeded);
    }

    /// <summary>Operators change server settings only: nothing here takes a card's access code or chip id, so an
    /// operator session can't be used to edit someone's card (card routes check the card's own access code).</summary>
    [Fact]
    public void OperatorRoutes_TakeNoCardCredentials()
    {
        var dtos = new[] { typeof(OperatorSettingsRequest), typeof(OperatorSetupStepRequest), typeof(OperatorServerListRequest), typeof(OperatorImagesRequest), typeof(OperatorLoginRequest) };
        foreach (var t in dtos)
            Assert.DoesNotContain(t.GetProperties(), p => p.Name is "AccessCode" or "ChipId" or "CardId" or "SessionId");
        var actions = typeof(OperatorController).GetMethods().Where(m => m.DeclaringType == typeof(OperatorController) && m.IsPublic);
        foreach (var m in actions)
            Assert.DoesNotContain(m.GetParameters(), p => p.ParameterType.Namespace?.Contains("Card", StringComparison.Ordinal) == true);
        var route = (RouteAttribute)typeof(OperatorController).GetCustomAttributes(typeof(RouteAttribute), false).Single();
        Assert.Equal("ui/operator", route.Template);
    }
}

public class OutboundTagSecretTests
{
    [Fact]
    public void Apply_UpdatesTrackedClients_AndCanClear()
    {
        var http = new HttpClient();
        var o = new OutboundTagSecret();
        o.Track(http);
        o.Apply("first-secret-value");
        Assert.Equal("first-secret-value", http.DefaultRequestHeaders.GetValues("X-Tag-Secret").Single());
        o.Apply("second-secret-value");
        Assert.Equal("second-secret-value", http.DefaultRequestHeaders.GetValues("X-Tag-Secret").Single());
        o.Apply("");
        Assert.False(http.DefaultRequestHeaders.Contains("X-Tag-Secret"));
    }
}

public class SetupUrlTests
{
    [Theory]
    [InlineData(new[] { "http://0.0.0.0:28080" }, "http://localhost:28080/setup")]
    [InlineData(new[] { "https://[::]:5001", "http://*:28181" }, "http://localhost:28181/setup")]
    [InlineData(new[] { "https://127.0.0.1:5001" }, "https://localhost:5001/setup")]
    [InlineData(new string[0], "http://localhost:28080/setup")]
    public void Url_PointsAtLocalhost(string[] addresses, string url)
    {
        Assert.Equal(url, SetupUrl.Url(addresses));
        Assert.Equal("Open " + url, SetupUrl.Line(addresses));
    }
}
