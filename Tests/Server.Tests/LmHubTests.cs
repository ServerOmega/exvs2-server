using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ServerInfinite.Controllers.UI;
using ServerInfinite.LmHubAdmin;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;
using Xunit;

namespace Server.Tests;

/// <summary>exvs2-lobbies 2026-11-19: the relay hub's LM catalog (lms.json) file format, reads and atomic writes.</summary>
public sealed class LmCatalogFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("lmcat-").FullName;
    private string P(string f) => Path.Combine(_dir, f);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    // The hub's own example (exvs2-lm-standin hub-lms.example.json), comments included.
    private const string HubExample = """
        // Named LMs for the relay hub (EXPERIMENTAL). Use with: hub --lms-file hub-lms.json
        {
          "default": "main",
          "lms": [
            { "id": "main", "name": "Main", "description": "default LM" },
            { "id": "casual", "name": "Casuals", "description": "anyone welcome", "maxCabs": 16 },
            { "id": "friends", "name": "Friends", "visibility": "private", "joinCodeFile": "friends.code", "maxCabs": 8 },
            { "id": "old", "public": false, "joinCode": "inline-code", "group": 5, "sharing": "shared-experimental", "seatConflict": "replace" }
          ]
        }
        """;

    [Fact]
    public void Reads_TheHubsFormat_WithCommentsAndAliases()
    {
        var doc = LmCatalogFile.Parse(HubExample);
        Assert.Equal("main", doc.Default);
        Assert.Equal(new[] { "main", "casual", "friends", "old" }, doc.Lms.Select(l => l.Id));
        var friends = doc.Find("friends")!;
        Assert.False(friends.Public);
        Assert.Equal("friends.code", friends.JoinCodeFile);
        Assert.Equal(8, friends.MaxCabs);
        var old = doc.Find("old")!;
        Assert.False(old.Public);
        Assert.Equal(5u, old.Group);
        Assert.Equal("shared-experimental", old.Sharing);
        Assert.Equal("replace", old.SeatConflict);
        Assert.All(doc.Lms, l => Assert.True(l.Enabled));
    }

    [Theory]
    [InlineData("""{"lms":[{"id":"a","enabled":true}]}""", "unknown LM key")]
    [InlineData("""{"lms":[{"id":"a"}],"extra":1}""", "unknown key")]
    [InlineData("""{"lms":[{"name":"x"}]}""", "needs an id")]
    [InlineData("""{"lms":[{"id":"a","visibility":"secret"}]}""", "visibility")]
    [InlineData("""{"lms":[{"id":"a","public":true,"visibility":"private"}]}""", "contradicts")]
    [InlineData("""{"lms":[{"id":"a","maxCabs":"many"}]}""", "maxCabs")]
    [InlineData("""not json""", "not valid JSON")]
    public void Refuses_WhatTheHubWouldRefuse(string json, string why)
    {
        var ex = Assert.Throws<InvalidDataException>(() => LmCatalogFile.Parse(json));
        Assert.Contains(why, ex.Message);
    }

    [Fact]
    public void Serialize_WritesOnlyHubKeys_AndRoundTrips()
    {
        var doc = LmCatalogFile.Parse(HubExample);
        doc.Lms.Add(new LmEntry { Id = "off", Enabled = false });
        var json = LmCatalogFile.Serialize(new LmCatalogDoc { Default = doc.Default, Lms = doc.Lms.Where(l => l.Enabled).ToList() });
        Assert.StartsWith("//", json);
        Assert.DoesNotContain("enabled", json, StringComparison.OrdinalIgnoreCase);
        var back = LmCatalogFile.Parse(json);
        Assert.Equal(4, back.Lms.Count);
        Assert.Equal("inline-code", back.Find("old")!.JoinCode); // an operator's inline code is kept as it was
        Assert.Equal("friends.code", back.Find("friends")!.JoinCodeFile);
        Assert.Null(back.Find("casual")!.Sharing);
    }

    [Fact]
    public void Problem_FollowsTheHubsRules()
    {
        var f = new LmCatalogFile(P("lms.json"));
        LmCatalogDoc D(params LmEntry[] l) => new() { Lms = l.ToList() };
        Assert.Null(f.Problem(D(new LmEntry { Id = "main" })));
        Assert.Contains("at least one", f.Problem(D(new LmEntry { Id = "main", Enabled = false })));
        Assert.Contains("listed twice", f.Problem(D(new LmEntry { Id = "a" }, new LmEntry { Id = "a", Enabled = false })));
        Assert.Contains("1-32", f.Problem(D(new LmEntry { Id = "Bad Id" })));
        Assert.Contains("max cabs", f.Problem(D(new LmEntry { Id = "a", MaxCabs = 17 })));
        Assert.Contains("max cabs", f.Problem(D(new LmEntry { Id = "a", MaxCabs = 0 })));
        Assert.Contains("sharing", f.Problem(D(new LmEntry { Id = "a", Sharing = "yes" })));
        Assert.Contains("seat conflict", f.Problem(D(new LmEntry { Id = "a", SeatConflict = "maybe" })));
        Assert.Contains("no join code", f.Problem(D(new LmEntry { Id = "a", Public = false })));
        Assert.Null(f.Problem(D(new LmEntry { Id = "main" }, new LmEntry { Id = "off", Public = false, Enabled = false }))); // a parked private LM needs no code yet
        Assert.Contains("missing or empty", f.Problem(D(new LmEntry { Id = "a", Public = false, JoinCodeFile = "nope.code" })));
        Assert.Contains("default LM", f.Problem(new LmCatalogDoc { Default = "b", Lms = { new LmEntry { Id = "a" }, new LmEntry { Id = "b", Enabled = false } } }));
        Assert.Null(f.Problem(D(new LmEntry { Id = "a", Public = false }), new HashSet<string> { "a" }));
    }

    [Fact]
    public void Write_IsAtomic_BacksUp_ParksDisabledLms_AndKeepsCodesOutOfTheList()
    {
        File.WriteAllText(P("lms.json"), HubExample);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(P("lms.json"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllText(P("friends.code"), "friends-code\n");
        var f = new LmCatalogFile(P("lms.json"), keepBackups: 3, now: Clock());
        var doc = f.Read();
        doc.Find("casual")!.Enabled = false;
        doc.Lms.Add(new LmEntry { Id = "vip", Name = "VIP", Public = false });
        var w = f.Write(doc, new Dictionary<string, string> { ["vip"] = "vip-secret-code" }, new Dictionary<string, string> { ["vip"] = "SERIAL123" });
        Assert.True(w.Ok, w.Error);
        Assert.NotNull(w.BackupName);
        Assert.Empty(Directory.GetFiles(_dir, "*.web-tmp"));

        var main = File.ReadAllText(P("lms.json"));
        Assert.DoesNotContain("vip-secret-code", main);
        Assert.DoesNotContain("SERIAL123", main);
        Assert.DoesNotContain("\"casual\"", main);
        Assert.Contains("\"joinCodeFile\": \"vip.code\"", main);
        Assert.Contains("\"serialFile\": \"vip.serial\"", main);
        Assert.Equal("vip-secret-code", File.ReadAllText(P("vip.code")).Trim());
        Assert.Contains("\"casual\"", File.ReadAllText(f.DisabledPath));
        // The hub file parses on its own (the hub never sees the disabled one).
        Assert.DoesNotContain(LmCatalogFile.Parse(main).Lms, l => l.Id == "casual");

        var again = f.Read();
        Assert.False(again.Find("casual")!.Enabled);
        Assert.True(f.HasJoinCode(again.Find("vip")!));
        Assert.True(f.HasSerial(again.Find("vip")!));

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(P("vip.code")));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(P("vip.serial")));
        }
    }

    [Fact]
    public void Write_KeepsAGroupReadableMode_ForAHubRunningAsAnotherUser()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(P("lms.json"), """{"lms":[{"id":"main"}]}""");
        File.SetUnixFileMode(P("lms.json"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        var f = new LmCatalogFile(P("lms.json"));
        var doc = f.Read();
        doc.Lms.Add(new LmEntry { Id = "p", Public = false });
        Assert.True(f.Write(doc, new Dictionary<string, string> { ["p"] = "code-1234" }).Ok);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead, File.GetUnixFileMode(P("lms.json")));
        // A secret is never world-readable, at most group-readable like the list.
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(P("p.code")));
    }

    [Fact]
    public void Write_RefusesABadCatalog_AndChangesNothing()
    {
        File.WriteAllText(P("lms.json"), """{"lms":[{"id":"main"}]}""");
        var before = File.ReadAllText(P("lms.json"));
        var f = new LmCatalogFile(P("lms.json"));
        var w = f.Write(new LmCatalogDoc { Lms = { new LmEntry { Id = "main", MaxCabs = 99 } } });
        Assert.False(w.Ok);
        Assert.Equal(before, File.ReadAllText(P("lms.json")));
        Assert.Empty(f.Backups());
    }

    [Fact]
    public void Backups_ArePruned()
    {
        File.WriteAllText(P("lms.json"), """{"lms":[{"id":"main"}]}""");
        var f = new LmCatalogFile(P("lms.json"), keepBackups: 2, now: Clock());
        for (var i = 0; i < 5; i++)
        {
            var d = f.Read();
            d.Find("main")!.Description = "v" + i;
            Assert.True(f.Write(d).Ok);
        }
        Assert.Equal(2, f.Backups().Count);
    }

    private static Func<DateTime> Clock()
    {
        var t = new DateTime(2026, 11, 19, 12, 0, 0);
        return () => t = t.AddSeconds(1);
    }
}

/// <summary>exvs2-lobbies 2026-11-19: the operator's LM catalog editor, hub apply and LM settings (server.json).</summary>
public sealed class LmHubServiceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("lmhub-").FullName;
    private readonly string _serverJson;
    private readonly ServerJsonStore _store;
    private readonly CardServerConfig _live;
    private readonly LmHubProcess _proc;
    private readonly LmHubService _svc;

    public LmHubServiceTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "Configurations"));
        _serverJson = Path.Combine(_dir, "Configurations", "server.json");
        File.Copy(Path.Combine(ServerJsonStoreTests.RepoRoot(), "Server-Infinite", "Configurations", "server.json"), _serverJson);
        _store = new ServerJsonStore(_serverJson);
        _live = _store.ReadConfig();
        LmHubService? svc = null;
        _proc = new LmHubProcess(() => svc!.HubConfig, () => svc!.BrowserConfig, _dir, new ListLogger<LmHubProcess>());
        svc = new LmHubService(_store, Options.Create(_live), _proc, _dir, new ListLogger<LmHubService>());
        _svc = svc;
    }

    public void Dispose()
    {
        _proc.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string P(string f) => Path.Combine(_dir, f);

    private void UseCatalog(string? json = """{"default":"main","lms":[{"id":"main","name":"Main"}]}""")
    {
        if (json is not null) File.WriteAllText(P("lms.json"), json);
        var r = _svc.SaveSettings(new LmSettingsRequest { LmsFile = "lms.json" }, true);
        Assert.True(r.Success, string.Join(" ", r.Messages));
    }

    private static string Json(object o) => JsonSerializer.Serialize(o);

    [Fact]
    public void ServerJson_HasTheLmHubSection_OffByDefault()
    {
        var c = _store.ReadConfig();
        Assert.False(c.LmHub.Managed);
        Assert.Equal("", c.LmHub.LmsFile);
        Assert.Equal("0.0.0.0:48100", c.LmHub.Listen);
        Assert.True(c.LmHub.RestartOnSave);
        Assert.Empty(c.LmHub.RestartCommand);
        var v = _svc.View(true);
        Assert.False(v.Configured);
        Assert.Equal("standalone", v.Hub.Mode);
        Assert.False(_svc.Edit(new LmCatalogEditRequest { Op = "add", Id = "x" }, true).Success);
    }

    [Fact]
    public void Add_Update_Disable_Default_Remove_RoundTrip()
    {
        UseCatalog();
        var add = _svc.Edit(new LmCatalogEditRequest { Op = "add", Id = "casual", Name = "Casuals", Description = "anyone", MaxCabs = 8, Group = 5, Apply = false }, true);
        Assert.True(add.Success, string.Join(" ", add.Messages));
        Assert.Contains(add.Messages, m => m.Contains("Restart the hub service"));
        var priv = _svc.Edit(new LmCatalogEditRequest { Op = "add", Id = "friends", Name = "Friends", Visibility = "private", JoinCode = "friends-only-123", Sharing = "shared-experimental", SeatConflict = "replace", Apply = false }, true);
        Assert.True(priv.Success, string.Join(" ", priv.Messages));
        var v = priv.View!;
        Assert.Equal(new[] { "main", "casual", "friends" }, v.Lms.Select(l => l.Id));
        var fr = v.Lms.Single(l => l.Id == "friends");
        Assert.True(fr.JoinCodeSet);
        Assert.Equal("file", fr.JoinCodeSource);
        Assert.Equal("private", fr.Visibility);
        Assert.Equal("shared-experimental", fr.Sharing);
        Assert.Equal("replace", fr.SeatConflict);
        Assert.Equal(8, v.Lms.Single(l => l.Id == "casual").MaxCabs);
        Assert.Equal(5u, v.Lms.Single(l => l.Id == "casual").Group);

        // Update keeps the code when none is sent; a new one replaces it.
        Assert.True(_svc.Edit(new LmCatalogEditRequest { Op = "update", Id = "friends", MaxCabs = 4, Apply = false }, true).Success);
        Assert.Equal("friends-only-123", File.ReadAllText(P("friends.code")).Trim());
        Assert.True(_svc.Edit(new LmCatalogEditRequest { Op = "update", Id = "friends", JoinCode = "new-code-456", Apply = false }, true).Success);
        Assert.Equal("new-code-456", File.ReadAllText(P("friends.code")).Trim());

        // Default + switch off + remove.
        var def = _svc.Edit(new LmCatalogEditRequest { Op = "default", Id = "casual", Apply = false }, true);
        Assert.Equal("casual", def.View!.DefaultId);
        Assert.False(_svc.Edit(new LmCatalogEditRequest { Op = "disable", Id = "casual", Apply = false }, true).Success);
        Assert.False(_svc.Edit(new LmCatalogEditRequest { Op = "remove", Id = "casual", Apply = false }, true).Success);
        var off = _svc.Edit(new LmCatalogEditRequest { Op = "disable", Id = "main", Apply = false }, true);
        Assert.True(off.Success, string.Join(" ", off.Messages));
        Assert.False(off.View!.Lms.Single(l => l.Id == "main").Enabled);
        Assert.DoesNotContain("\"main\"", File.ReadAllText(P("lms.json")));
        Assert.Contains("\"main\"", File.ReadAllText(P("lms.disabled.json")));
        Assert.True(_svc.Edit(new LmCatalogEditRequest { Op = "enable", Id = "main", Apply = false }, true).Success);
        var rm = _svc.Edit(new LmCatalogEditRequest { Op = "remove", Id = "friends", Apply = false }, true);
        Assert.True(rm.Success);
        Assert.DoesNotContain(rm.View!.Lms, l => l.Id == "friends");

        // Public again: the code reference goes away.
        Assert.True(_svc.Edit(new LmCatalogEditRequest { Op = "add", Id = "p2", Visibility = "private", JoinCode = "abcd1234", Apply = false }, true).Success);
        Assert.True(_svc.Edit(new LmCatalogEditRequest { Op = "update", Id = "p2", Visibility = "public", Apply = false }, true).Success);
        Assert.DoesNotContain("p2.code", File.ReadAllText(P("lms.json")));
    }

    [Theory]
    [InlineData("add", "Bad Id", null, null, null, "1-32")]
    [InlineData("add", "main", null, null, null, "already")]
    [InlineData("add", "x", "private", null, null, "needs a join code")]
    [InlineData("add", "x", "private", "ab", null, "4-64")]
    [InlineData("add", "x", "private", "has space", null, "4-64")]
    [InlineData("add", "x", "public", "abcd1234", null, "Only a private LM")]
    [InlineData("add", "x", "hidden", null, null, "public or private")]
    [InlineData("add", "x", null, null, 17, "1-16")]
    [InlineData("add", "x", null, null, 0, "1-16")]
    [InlineData("update", "nope", null, null, null, "isn't in the list")]
    [InlineData("frobnicate", "main", null, null, null, "Unknown operation")]
    public void Edit_Validates(string op, string id, string? vis, string? code, int? max, string why)
    {
        UseCatalog();
        var before = File.ReadAllText(P("lms.json"));
        var r = _svc.Edit(new LmCatalogEditRequest { Op = op, Id = id, Visibility = vis, JoinCode = code, MaxCabs = max, Apply = false }, true);
        Assert.False(r.Success);
        Assert.Contains(r.Messages, m => m.Contains(why, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(before, File.ReadAllText(P("lms.json")));
    }

    [Theory]
    [InlineData("<b>x</b>", null, null, null, "< >")]
    [InlineData(null, "<script>", null, null, "< >")]
    [InlineData(null, null, "maybe", null, "isolated or shared")]
    [InlineData(null, null, null, "sometimes", "keep or replace")]
    public void Edit_RefusesBadText(string? name, string? desc, string? sharing, string? conflict, string why)
    {
        UseCatalog();
        var r = _svc.Edit(new LmCatalogEditRequest { Op = "update", Id = "main", Name = name, Description = desc, Sharing = sharing, SeatConflict = conflict, Apply = false }, true);
        Assert.False(r.Success);
        Assert.Contains(r.Messages, m => m.Contains(why));
    }

    [Fact]
    public void AnUnreadableCatalog_IsReported_AndNeverOverwritten()
    {
        UseCatalog("""{"lms":[{"id":"main","bogus":1}]}""");
        var before = File.ReadAllText(P("lms.json"));
        var v = _svc.View(true);
        Assert.Contains("unknown LM key", v.Error);
        var r = _svc.Edit(new LmCatalogEditRequest { Op = "add", Id = "x", Apply = false }, true);
        Assert.False(r.Success);
        Assert.Equal(before, File.ReadAllText(P("lms.json")));
    }

    [Fact]
    public void SecretsNeverAppear_InViewsOrReplies()
    {
        UseCatalog("""{"lms":[{"id":"main"},{"id":"inl","visibility":"private","joinCode":"INLINE-SECRET-1"}]}""");
        var add = _svc.Edit(new LmCatalogEditRequest { Op = "add", Id = "vip", Visibility = "private", JoinCode = "JOIN-SECRET-42", Serial = "SERIAL-SECRET-7", Apply = false }, true);
        Assert.True(add.Success, string.Join(" ", add.Messages));
        File.WriteAllText(P("relay.token"), "TOKEN-SECRET-99");
        Assert.True(_svc.SaveSettings(new LmSettingsRequest { TokenFile = P("relay.token") }, true).Success);
        foreach (var json in new[] { Json(add), Json(_svc.View(true)), Json(_svc.View(false)) })
        {
            Assert.DoesNotContain("JOIN-SECRET-42", json);
            Assert.DoesNotContain("SERIAL-SECRET-7", json);
            Assert.DoesNotContain("INLINE-SECRET-1", json);
            Assert.DoesNotContain("TOKEN-SECRET-99", json);
        }
        var v = _svc.View(true);
        Assert.True(v.Settings.TokenFileExists);
        Assert.Equal("inline", v.Lms.Single(l => l.Id == "inl").JoinCodeSource);
        Assert.True(v.Lms.Single(l => l.Id == "vip").SerialSet);
        // The inline code an operator wrote by hand stays where it was.
        Assert.Contains("INLINE-SECRET-1", File.ReadAllText(P("lms.json")));
    }

    [Fact]
    public void Settings_ArePersisted_Validated_AndSayRestartNeeded()
    {
        var r = _svc.SaveSettings(new LmSettingsRequest
        {
            Enabled = true, Source = "http", HttpUrl = "http://127.0.0.1:48101/lms", RefreshSeconds = 30, PickFreshSeconds = 3, TimeoutSeconds = 10,
            AllowPrivate = false, SeatStatusSeconds = 12, HubAddress = "hub.example.org:48100", ListRelayId = "webui-2",
            ServerBrowserEnabled = false, IncludeConfiguredMatchmaker = false, ProbeSeconds = 60, ProbeTimeoutMs = 2000, PlayerProbesPerMinute = 6,
            LmsFile = "hub/lms.json", HubListen = "0.0.0.0:48200", HubSeatHoldSeconds = 30, HubMaxRelays = 16, HubRestartOnSave = false,
            HubRestartDelaySeconds = 10, HubControlTokenFile = "none",
        }, true);
        Assert.True(r.Success, string.Join(" ", r.Messages));
        Assert.Contains(LmHubService.RLmBrowser, r.View!.RestartNeeded);
        var c = _store.ReadConfig();
        Assert.True(c.LmBrowser.Enabled);
        Assert.Equal("Http", c.LmBrowser.Source);
        Assert.Equal("http://127.0.0.1:48101/lms", c.LmBrowser.HttpUrl);
        Assert.Equal(30, c.LmBrowser.RefreshSeconds);
        Assert.False(c.LmBrowser.AllowPrivate);
        Assert.Equal("hub.example.org:48100", c.LmBrowser.HubAddress);
        Assert.False(c.LmBrowser.ServerBrowser.Enabled);
        Assert.Equal(60, c.LmBrowser.ServerBrowser.ProbeSeconds);
        Assert.Equal("hub/lms.json", c.LmHub.LmsFile);
        Assert.Equal("0.0.0.0:48200", c.LmHub.Listen);
        Assert.Equal(16, c.LmHub.MaxRelays);
        Assert.False(c.LmHub.RestartOnSave);
        Assert.Single(_store.Backups());
        // The rest of server.json is untouched.
        Assert.Equal(_live.OnlineMatching.MatchUrl, c.OnlineMatching.MatchUrl);

        // CreateLmsFile makes a one-LM list the hub accepts.
        var mk = _svc.SaveSettings(new LmSettingsRequest { CreateLmsFile = true }, true);
        Assert.True(mk.Success);
        Assert.True(File.Exists(P("hub/lms.json")));
        Assert.Equal("main", LmCatalogFile.Parse(File.ReadAllText(P("hub/lms.json"))).Default);
        Assert.Equal("main", mk.View!.DefaultId);
    }

    [Theory]
    [InlineData("Source", "Ftp", "Cli, Http or File")]
    [InlineData("HubAddress", "no-port", "HOST:PORT")]
    [InlineData("HttpUrl", "ftp://x/y", "http://")]
    [InlineData("ListRelayId", "bad id!", "list relay")]
    [InlineData("HubListen", "anywhere", "IP:PORT")]
    [InlineData("LmsFile", "lms.txt", ".json")]
    [InlineData("RelayProgram", "/no/such/Exvs2LmStandin.Host", "doesn't exist")]
    public void Settings_RefuseBadText(string field, string value, string why)
    {
        var r = new LmSettingsRequest();
        typeof(LmSettingsRequest).GetProperty(field)!.SetValue(r, value);
        var before = File.ReadAllText(_serverJson);
        var res = _svc.SaveSettings(r, true);
        Assert.False(res.Success);
        Assert.Contains(res.Messages, m => m.Contains(why));
        Assert.Equal(before, File.ReadAllText(_serverJson));
    }

    [Theory]
    [InlineData(2, null, null, "Refresh")]
    [InlineData(null, 1, null, "Timeout")]
    [InlineData(null, null, 0, "Max relays")]
    public void Settings_RefuseOutOfRangeNumbers(int? refresh, int? timeout, int? maxRelays, string why)
    {
        var res = _svc.SaveSettings(new LmSettingsRequest { RefreshSeconds = refresh, TimeoutSeconds = timeout, HubMaxRelays = maxRelays }, true);
        Assert.False(res.Success);
        Assert.Contains(res.Messages, m => m.Contains(why));
    }

    [Fact]
    public void ProgramPaths_OnlyFromThisPc()
    {
        var prog = P("fake-host");
        File.WriteAllText(prog, "");
        var remote = _svc.SaveSettings(new LmSettingsRequest { RelayProgram = prog }, isLoopback: false);
        Assert.False(remote.Success);
        Assert.Contains(remote.Messages, m => m.Contains("PC running the server"));
        Assert.False(_svc.SaveSettings(new LmSettingsRequest { HubProgram = prog }, isLoopback: false).Success);
        Assert.False(_svc.View(false).Settings.CanEditPrograms);
        // Other fields are fine from a password session.
        Assert.True(_svc.SaveSettings(new LmSettingsRequest { RefreshSeconds = 20 }, isLoopback: false).Success);
        Assert.True(_svc.SaveSettings(new LmSettingsRequest { RelayProgram = prog }, isLoopback: true).Success);
        Assert.True(_svc.View(true).Settings.CanEditPrograms);
    }

    [Fact]
    public void Managed_NeedsAnLmList()
    {
        var r = _svc.SaveSettings(new LmSettingsRequest { HubManaged = true }, true);
        Assert.False(r.Success);
        Assert.Contains(r.Messages, m => m.Contains("LM list file"));
    }

    [Fact]
    public void Standalone_Apply_RunsTheConfiguredRestartCommand_WithoutAShell()
    {
        if (OperatingSystem.IsWindows()) return;
        UseCatalog();
        var marker = P("restarted.txt");
        var script = P("restart-hub.sh");
        File.WriteAllText(script, "#!/bin/sh\necho \"$1\" > \"$2\"\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // RestartCommand is file-only (never from the web): write it like an operator would.
        Assert.True(_store.Update(s =>
        {
            var hub = ServerJsonStore.Obj(s, "LmHub");
            hub["RestartCommand"] = new System.Text.Json.Nodes.JsonArray(script, "exvs2-hub-seat; rm -rf /", marker);
        }).Ok);
        var add = _svc.Edit(new LmCatalogEditRequest { Op = "add", Id = "casual", Apply = true }, true);
        Assert.True(add.Success);
        Assert.Contains(add.Messages, m => m.Contains("restart command ran"));
        Assert.Equal("exvs2-hub-seat; rm -rf /", File.ReadAllText(marker).Trim()); // one argument, never a shell line
        Assert.False(add.View!.Hub.PendingApply);
        Assert.True(add.View.Hub.RestartCommandSet);

        Assert.True(_svc.Edit(new LmCatalogEditRequest { Op = "update", Id = "casual", MaxCabs = 4, Apply = false }, true).Success);
        Assert.True(_svc.View(true).Hub.PendingApply);

        Assert.True(_store.Update(s => ServerJsonStore.Obj(s, "LmHub")["RestartCommand"] = new System.Text.Json.Nodes.JsonArray("/bin/false")).Ok);
        var fail = _svc.HubAction(new LmHubActionRequest { Action = "apply" }, true);
        Assert.Contains(fail.Messages, m => m.Contains("failed"));
        Assert.False(_svc.HubAction(new LmHubActionRequest { Action = "restart" }, true).Success); // not managed
    }

    [Fact]
    public void Managed_Hub_StartsWithTheCatalog_RestartsOnSave_AndStops()
    {
        if (OperatingSystem.IsWindows()) return;
        UseCatalog();
        var args = P("hub-args.txt");
        var host = P("fake-hub.sh");
        File.WriteAllText(host, $"#!/bin/sh\necho \"$@\" >> \"{args}\"\necho \"EXVS2 LM relay hub (EXPERIMENTAL) listening on TCP 0.0.0.0:48100\"\nexec sleep 60\n");
        File.SetUnixFileMode(host, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(P("relay.token"), "x");
        var on = _svc.SaveSettings(new LmSettingsRequest { HubProgram = host, HubTokenFile = "relay.token", HubListen = "127.0.0.1:48555", HubManaged = true, HubRestartDelaySeconds = 0 }, true);
        Assert.True(on.Success, string.Join(" ", on.Messages));
        Assert.Contains(on.Messages, m => m == "Hub started.");
        Assert.True(_proc.Running);
        var first = _proc.Pid;
        Assert.Equal("managed", on.View!.Hub.Mode);
        WaitFor(() => File.Exists(args) && File.ReadAllText(args).Contains("--lms-file"));
        var line = File.ReadAllLines(args)[0];
        Assert.StartsWith("hub --listen 127.0.0.1:48555 --lms-file " + P("lms.json"), line);
        Assert.Contains("--token-file " + P("relay.token"), line);
        Assert.Contains("--seat-state-file " + P("hub-seats.json"), line);

        // A catalog save restarts it (RestartOnSave is on by default).
        var add = _svc.Edit(new LmCatalogEditRequest { Op = "add", Id = "casual" }, true);
        Assert.True(add.Success);
        Assert.Contains(add.Messages, m => m.StartsWith("Hub restarted"));
        Assert.True(_proc.Running);
        Assert.NotEqual(first, _proc.Pid);
        Assert.False(add.View!.Hub.PendingApply);
        WaitFor(() => _svc.View(true).Hub.RecentLog.Any(l => l.Contains("listening")));

        var stop = _svc.HubAction(new LmHubActionRequest { Action = "stop" }, true);
        Assert.True(stop.Success);
        Assert.False(_proc.Running);
        Assert.True(_svc.HubAction(new LmHubActionRequest { Action = "start" }, true).Success);
        Assert.True(_proc.Running);
        var off = _svc.SaveSettings(new LmSettingsRequest { HubManaged = false }, true);
        Assert.Contains(off.Messages, m => m.Contains("Managed hub stopped"));
        Assert.False(_proc.Running);
    }

    [Fact]
    public void Managed_Hub_ComesBackAfterItExits()
    {
        if (OperatingSystem.IsWindows()) return;
        UseCatalog();
        var count = P("starts.txt");
        var host = P("flaky-hub.sh");
        File.WriteAllText(host, $"#!/bin/sh\necho x >> \"{count}\"\nsleep 0.3\nexit 3\n");
        File.SetUnixFileMode(host, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(P("relay.token"), "x");
        Assert.True(_svc.SaveSettings(new LmSettingsRequest { HubProgram = host, HubTokenFile = "relay.token", HubRestartDelaySeconds = 1, HubManaged = true }, true).Success);
        WaitFor(() => File.Exists(count) && File.ReadAllLines(count).Length >= 2, 10_000);
        Assert.Equal(3, _proc.LastExitCode ?? 3);
        _proc.Stop();
    }

    private static void WaitFor(Func<bool> cond, int ms = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (!cond())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("condition not met");
            Thread.Sleep(50);
        }
    }
}

public class LmHubProcessTests
{
    private static readonly string Base = Path.GetTempPath();

    [Fact]
    public void Build_SaysWhatIsMissing()
    {
        LmHubProcess.Build(new LmHubConfigurations(), new LmBrowserConfigurations(), Base, out var p1);
        Assert.Contains("hub program", p1);
        var exe = typeof(LmHubProcessTests).Assembly.Location; // any existing file
        LmHubProcess.Build(new LmHubConfigurations { Program = exe }, new(), Base, out var p2);
        Assert.Contains("LmsFile", p2);
        LmHubProcess.Build(new LmHubConfigurations { Program = exe, LmsFile = "/no/such/lms.json" }, new(), Base, out var p3);
        Assert.Contains("doesn't exist yet", p3);
    }

    [Fact]
    public void Build_UsesRelaysFile_OrToken_AndControlTokenFallbacks()
    {
        var dir = Directory.CreateTempSubdirectory("lmargs-").FullName;
        try
        {
            foreach (var f in new[] { "lms.json", "t.token", "relays.txt", "c.token" }) File.WriteAllText(Path.Combine(dir, f), "x");
            var exe = typeof(LmHubProcessTests).Assembly.Location;
            var b = new LmBrowserConfigurations { RelayProgram = exe, TokenFile = "t.token", SeatControlTokenFile = "c.token" };
            var l = LmHubProcess.Build(new LmHubConfigurations { LmsFile = "lms.json", SeatHoldSeconds = 99999, MaxRelays = 0 }, b, dir, out var p);
            Assert.Null(p);
            Assert.Equal(exe, l.Program);
            var a = string.Join(" ", l.Args);
            Assert.Contains("--token-file " + Path.Combine(dir, "t.token"), a);
            Assert.Contains("--control-token-file " + Path.Combine(dir, "c.token"), a);
            Assert.Contains("--seat-hold-s 3600", a);
            Assert.Contains("--max-relays 1", a);
            Assert.Equal(dir, l.WorkingDir);

            var r = LmHubProcess.Build(new LmHubConfigurations { LmsFile = "lms.json", RelaysFile = "relays.txt", ControlTokenFile = "none", SeatStateFile = "none" }, b, dir, out p);
            Assert.Null(p);
            var ra = string.Join(" ", r.Args);
            Assert.Contains("--relays-file", ra);
            Assert.DoesNotContain("--token-file", ra);
            Assert.DoesNotContain("--control-token-file", ra);
            Assert.Contains("--seat-state-file none", ra);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void MaskTokens_HidesTokenLikeRuns()
    {
        Assert.Equal("token ••••", LmHubProcess.MaskTokens("token " + new string('a', 40)));
        Assert.Equal("LM 'main' (Main): public, up to 16 cabs", LmHubProcess.MaskTokens("LM 'main' (Main): public, up to 16 cabs"));
    }

    [Fact]
    public void ManagedOff_StartsNothing()
    {
        var p = new LmHubProcess(() => new LmHubConfigurations(), () => new LmBrowserConfigurations(), Base, new ListLogger<LmHubProcess>());
        Assert.True(p.StartAsync(default).IsCompletedSuccessfully);
        Assert.False(p.Running);
        Assert.Null(p.LastError);
    }

    [Fact]
    public void LmBrowserDefaults_FillFromTheManagedHub_ButSetValuesWin()
    {
        var h = new LmHubConfigurations { Managed = true, Program = "/opt/hub/Exvs2LmStandin.Host", Listen = "0.0.0.0:48100", TokenFile = "/opt/hub/relay.token", ControlTokenFile = "/opt/hub/control.token" };
        var e = LmBrowserDefaults.Effective(new LmBrowserConfigurations(), h, "/srv");
        Assert.Equal("127.0.0.1:48100", e.HubAddress);
        Assert.Equal("/opt/hub/Exvs2LmStandin.Host", e.RelayProgram);
        Assert.Equal("/opt/hub/relay.token", e.TokenFile);
        Assert.Equal("/opt/hub/control.token", e.SeatControlTokenFile);
        var set = LmBrowserDefaults.Effective(new LmBrowserConfigurations { HubAddress = "hub.example.org:48100" }, h, "/srv");
        Assert.Equal("hub.example.org:48100", set.HubAddress);
        var unmanaged = new LmBrowserConfigurations();
        Assert.Same(unmanaged, LmBrowserDefaults.Effective(unmanaged, new LmHubConfigurations(), "/srv"));
        Assert.Equal("", LmBrowserDefaults.Effective(new LmBrowserConfigurations(), new LmHubConfigurations { Managed = true, ControlTokenFile = "none" }, "/srv").SeatControlTokenFile);
    }
}

/// <summary>exvs2-lobbies 2026-11-19: ui/operator/lms is operator only, like ui/operator.</summary>
public sealed class LmHubOperatorControllerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("lmctl-").FullName;
    private readonly OperatorAccess _access;
    private readonly LmHubService _svc;
    private readonly LmHubProcess _proc;

    public LmHubOperatorControllerTests()
    {
        var path = Path.Combine(_dir, "server.json");
        File.Copy(Path.Combine(ServerJsonStoreTests.RepoRoot(), "Server-Infinite", "Configurations", "server.json"), path);
        var store = new ServerJsonStore(path);
        var live = store.ReadConfig();
        live.WebSetup.OperatorPasswordHash = OperatorPassword.Hash("operator-pass", 20_000);
        _access = new OperatorAccess(Options.Create(live));
        _proc = new LmHubProcess(() => live.LmHub, () => live.LmBrowser, _dir, new ListLogger<LmHubProcess>());
        _svc = new LmHubService(store, Options.Create(live), _proc, _dir, new ListLogger<LmHubService>());
        File.WriteAllText(Path.Combine(_dir, "lms.json"), """{"lms":[{"id":"main"},{"id":"p","visibility":"private","joinCode":"CTL-SECRET-1"}]}""");
        Assert.True(_svc.SaveSettings(new LmSettingsRequest { LmsFile = "lms.json" }, true).Success);
    }

    public void Dispose()
    {
        _proc.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private LmHubOperatorController Ctl(string ip, string? session = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        if (session is not null) ctx.Request.Headers[OperatorAccess.SessionHeader] = session;
        return new LmHubOperatorController(_access, _svc) { ControllerContext = new ControllerContext { HttpContext = ctx } };
    }

    private static int Code<T>(ActionResult<T> r) => r.Result is ObjectResult o ? o.StatusCode ?? 200 : 200;

    [Fact]
    public void Lan_WithoutSession_IsRefusedEverywhere_AndGetsNoValues()
    {
        var c = Ctl("192.168.1.50");
        var get = c.Get();
        Assert.Equal(403, Code(get));
        Assert.DoesNotContain("lms.json", JsonSerializer.Serialize((get.Result as ObjectResult)!.Value));
        Assert.Equal(403, Code(c.Edit(new LmCatalogEditRequest { Op = "add", Id = "x" })));
        Assert.Equal(403, Code(c.Hub(new LmHubActionRequest { Action = "apply" })));
        Assert.Equal(403, Code(c.Settings(new LmSettingsRequest { Enabled = true })));
        Assert.DoesNotContain("\"x\"", File.ReadAllText(Path.Combine(_dir, "lms.json")));
    }

    [Fact]
    public void Loopback_AndPasswordSession_AreAllowed_AndNoSecretComesBack()
    {
        Assert.Equal(403, Code(Ctl("127.0.0.1").Get()));
        _access.Login(IPAddress.Loopback, "operator-pass", out var localSession);
        var local = Ctl("127.0.0.1", localSession).Get();
        Assert.Equal(200, Code(local));
        Assert.True(local.Value!.Settings.CanEditPrograms);
        Assert.DoesNotContain("CTL-SECRET-1", JsonSerializer.Serialize(local.Value));

        var login = new OperatorController(_access, null!) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { Connection = { RemoteIpAddress = IPAddress.Parse("192.168.1.50") } } } }
            .Login(new OperatorLoginRequest { Password = "operator-pass" }).Value!;
        Assert.True(login.Success);
        var c = Ctl("192.168.1.50", login.Session);
        var v = c.Get().Value!;
        Assert.False(v.Settings.CanEditPrograms);
        var add = c.Edit(new LmCatalogEditRequest { Op = "add", Id = "casual", Name = "Casuals", Apply = false }).Value!;
        Assert.True(add.Success, string.Join(" ", add.Messages));
        Assert.DoesNotContain("CTL-SECRET-1", JsonSerializer.Serialize(add));
    }

    [Fact]
    public void Routes_TakeNoCardCredentials()
    {
        foreach (var t in new[] { typeof(LmCatalogEditRequest), typeof(LmHubActionRequest), typeof(LmSettingsRequest) })
            Assert.DoesNotContain(t.GetProperties(), p => p.Name is "AccessCode" or "ChipId" or "CardId" or "SessionId");
        var route = (RouteAttribute)typeof(LmHubOperatorController).GetCustomAttributes(typeof(RouteAttribute), false).Single();
        Assert.Equal("ui/operator/lms", route.Template);
        // RestartCommand (runs a program) can't be set from the web.
        Assert.Null(typeof(LmSettingsRequest).GetProperty("RestartCommand"));
    }
}
