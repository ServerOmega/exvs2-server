using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Setup;
using Xunit;

namespace Server.Tests;

public class SetupRedirectRulesTests
{
    [Theory]
    [InlineData("/")]
    [InlineData("")]
    [InlineData("/index")]
    [InlineData("/ServerBrowser")]
    [InlineData("/serverbrowser/")]
    [InlineData("/GlobalLeaderboards")]
    [InlineData("/ServerMobileSuitUsages")]
    [InlineData("/ServerPlayerLevelRanks")]
    [InlineData("/SingularCardLogin")]
    [InlineData("/Cards")]
    [InlineData("/Cards/Customize/ABC123")]
    [InlineData("/Cards/Teams/ABC123/5")]
    [InlineData("/settings")]
    [InlineData("/ServerBrowser?tab=lms")]
    public void WebUiPages_Count(string path) => Assert.True(SetupRedirectRules.IsWebUiPage(path));

    [Theory]
    [InlineData("/setup")]
    [InlineData("/Setup/")]
    [InlineData("/ui/card/getAll")]
    [InlineData("/ui/operator/status")]
    [InlineData("/ui/operator/settings")]
    [InlineData("/match")]
    [InlineData("/match/status")]
    [InlineData("/status")]
    [InlineData("/tag/rooms")]
    [InlineData("/leaderboard")]
    [InlineData("/mms/whatever")]
    [InlineData("/mucha_activation")]
    [InlineData("/sys/servlet/PowerOn")]
    [InlineData("/upload")]
    [InlineData("/_framework/blazor.webassembly.js")]
    [InlineData("/_framework/dotnet.wasm")]
    [InlineData("/css/app.css")]
    [InlineData("/favicon.ico")]
    [InlineData("/index.html")]
    [InlineData("/Cards/app.js")]
    [InlineData("/appsettings.json")]
    public void ApiGameAndStatic_NeverCount(string path) => Assert.False(SetupRedirectRules.IsWebUiPage(path));

    [Theory]
    [InlineData("GET", "text/html,application/xhtml+xml,*/*;q=0.8", true)]
    [InlineData("HEAD", "text/html", true)]
    [InlineData("POST", "text/html", false)]          // the cabs' card server is POST /
    [InlineData("GET", "application/json", false)]    // fetch() from the web app
    [InlineData("GET", "*/*", false)]
    [InlineData("GET", null, false)]
    [InlineData("GET", "application/protobuf", false)]
    public void PageRequest_IsBrowserGetForHtml(string method, string? accept, bool expected) =>
        Assert.Equal(expected, SetupRedirectRules.IsPageRequest(method, accept));

    [Fact]
    public void Redirect_OnlyOperator_OnlyIncomplete_OnlyPages()
    {
        Assert.True(SetupRedirectRules.ShouldRedirect("/", canChangeSettings: true, setupCompleted: false));
        Assert.False(SetupRedirectRules.ShouldRedirect("/", canChangeSettings: false, setupCompleted: false)); // player
        Assert.False(SetupRedirectRules.ShouldRedirect("/", canChangeSettings: true, setupCompleted: true));   // done or skipped
        Assert.False(SetupRedirectRules.ShouldRedirect("/setup", true, false));                                // no loop
        Assert.False(SetupRedirectRules.ShouldRedirect("/ui/operator/settings", true, false));
    }
}

public class SetupRedirectMiddlewareTests
{
    private static (int status, string? location, bool nextCalled) Run(CardServerConfig cfg, string method, string path, string? accept,
        IPAddress remote, string? session = null, OperatorAccess? access = null)
    {
        access ??= TestOperators.Empty(cfg);
        var called = false;
        var mw = new SetupRedirectMiddleware(_ => { called = true; return Task.CompletedTask; });
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        if (accept is not null) ctx.Request.Headers.Accept = accept;
        if (session is not null) ctx.Request.Headers[OperatorAccess.SessionHeader] = session;
        ctx.Connection.RemoteIpAddress = remote;
        mw.InvokeAsync(ctx, Options.Create(cfg), access).GetAwaiter().GetResult();
        return (ctx.Response.StatusCode, ctx.Response.Headers.Location.FirstOrDefault(), called);
    }

    private const string Html = "text/html,application/xhtml+xml";

    [Fact]
    public void ThisPc_PageLoad_GoesToSetup()
    {
        var r = Run(new CardServerConfig(), "GET", "/ServerBrowser", Html, IPAddress.Loopback);
        Assert.Equal(302, r.status);
        Assert.Equal("/setup", r.location);
        Assert.False(r.nextCalled);
        var v6 = Run(new CardServerConfig(), "GET", "/", Html, IPAddress.IPv6Loopback);
        Assert.Equal(302, v6.status);
        var mapped = Run(new CardServerConfig(), "GET", "/", Html, IPAddress.Loopback.MapToIPv6());
        Assert.Equal(302, mapped.status);
    }

    [Fact]
    public void Players_AndRemote_AreNotRedirected()
    {
        var r = Run(new CardServerConfig(), "GET", "/ServerBrowser", Html, IPAddress.Parse("192.168.1.20"));
        Assert.True(r.nextCalled);
        Assert.Null(r.location);
    }

    [Fact]
    public void SignedInOperator_WithSessionHeader_IsRedirected()
    {
        var cfg = new CardServerConfig();
        var access = TestOperators.With(cfg, password: "correct horse battery");
        Assert.Equal(OperatorAccess.LoginResult.Ok, access.Login(IPAddress.Parse("192.168.1.20"), "admin", "correct horse battery", out var session));
        var r = Run(cfg, "GET", "/", Html, IPAddress.Parse("192.168.1.20"), session, access);
        Assert.Equal(302, r.status);
        var bad = Run(cfg, "GET", "/", Html, IPAddress.Parse("192.168.1.20"), "00", access);
        Assert.True(bad.nextCalled);
    }

    [Fact]
    public void LoopbackOff_ThisPcIsAPlayer()
    {
        var cfg = new CardServerConfig();
        cfg.WebSetup.LoopbackIsOperator = false;
        Assert.True(Run(cfg, "GET", "/", Html, IPAddress.Loopback, access: TestOperators.With(cfg)).nextCalled);
    }

    [Fact]
    public void CompletedOrSkipped_NoRedirect()
    {
        var cfg = new CardServerConfig();
        cfg.WebSetup.Completed = true;
        Assert.True(Run(cfg, "GET", "/", Html, IPAddress.Loopback, access: TestOperators.With(cfg)).nextCalled);
    }

    [Fact]
    public void NoAdminYet_ThisPcGoesToSetup_EvenAfterOldSetupFinished()
    {
        var cfg = new CardServerConfig();
        cfg.WebSetup.Completed = true; // upgraded server
        Assert.Equal(302, Run(cfg, "GET", "/", Html, IPAddress.Loopback).status);
        Assert.True(Run(cfg, "GET", "/", Html, IPAddress.Parse("192.168.1.20")).nextCalled); // never players or LAN
    }

    [Fact]
    public void UpgradedInstall_WithoutWebSetupBlock_IsIncomplete()
    {
        // An old server.json has no WebSetup: defaults mean "not finished", so this PC is sent to /setup once.
        Assert.False(new CardServerConfig().WebSetup.Completed);
        Assert.Equal(302, Run(new CardServerConfig(), "GET", "/", Html, IPAddress.Loopback).status);
    }

    [Theory]
    [InlineData("POST", "/", "application/x-protobuf")]                  // cab card server
    [InlineData("GET", "/match/status", "application/json")]
    [InlineData("GET", "/status", Html)]
    [InlineData("GET", "/ui/operator/status", "application/json")]
    [InlineData("GET", "/ui/card/getAll", Html)]
    [InlineData("POST", "/match", "application/json")]
    [InlineData("GET", "/tag/rooms", "application/json")]
    [InlineData("GET", "/sys/servlet/PowerOn", Html)]
    [InlineData("GET", "/_framework/blazor.webassembly.js", "*/*")]
    [InlineData("GET", "/css/app.css", Html)]
    [InlineData("GET", "/setup", Html)]
    public void ApiGameStaticAndSetup_PassThrough_EvenForThisPc(string method, string path, string accept)
    {
        var r = Run(new CardServerConfig(), method, path, accept, IPAddress.Loopback);
        Assert.True(r.nextCalled);
        Assert.Null(r.location);
    }
}

public class SetupBrowserTests
{
    private static SetupBrowserAction D(bool completed = false, bool setting = true, bool flag = false, bool win = false, bool linux = true,
        bool interactive = true, string? display = ":0", string? wayland = null, string? xdg = "/usr/bin/xdg-open") =>
        SetupBrowser.Decide(completed, setting, flag, win, linux, interactive, display, wayland, xdg);

    [Fact]
    public void Windows_UsesShell() => Assert.Equal(SetupBrowserAction.WindowsShell, D(win: true, linux: false, display: null, xdg: null));

    [Fact]
    public void Linux_WithDesktop_UsesXdgOpen()
    {
        Assert.Equal(SetupBrowserAction.XdgOpen, D());
        Assert.Equal(SetupBrowserAction.XdgOpen, D(display: null, wayland: "wayland-0"));
    }

    [Fact]
    public void Linux_Headless_OrNoXdgOpen_JustPrints()
    {
        Assert.Equal(SetupBrowserAction.None, D(display: null, wayland: null));
        Assert.Equal(SetupBrowserAction.None, D(display: "  ", wayland: ""));
        Assert.Equal(SetupBrowserAction.None, D(xdg: null));
    }

    [Fact]
    public void Off_WhenDone_Disabled_Flagged_NonInteractive_OrOtherOs()
    {
        Assert.Equal(SetupBrowserAction.None, D(completed: true));
        Assert.Equal(SetupBrowserAction.None, D(setting: false));
        Assert.Equal(SetupBrowserAction.None, D(flag: true));
        Assert.Equal(SetupBrowserAction.None, D(interactive: false));           // Windows service etc.
        Assert.Equal(SetupBrowserAction.None, D(win: true, linux: false, flag: true));
        Assert.Equal(SetupBrowserAction.None, D(win: false, linux: false));     // macOS: print only
    }

    [Fact]
    public void Flag_IsRemovedFromConfigArgs()
    {
        var (rest, flag) = SetupBrowser.StripFlag(new[] { "--urls", "http://x:1", "--No-Browser" });
        Assert.True(flag);
        Assert.Equal(new[] { "--urls", "http://x:1" }, rest);
        var (rest2, flag2) = SetupBrowser.StripFlag(null);
        Assert.False(flag2);
        Assert.Empty(rest2);
    }

    [Fact]
    public void Config_DefaultsOn_AndShippedFileHasIt()
    {
        Assert.True(new WebSetupConfigurations().OpenSetupInBrowser);
        var shipped = File.ReadAllText(Path.Combine(ServerJsonStoreTests.RepoRoot(), "Server-Infinite", "Configurations", "server.json"));
        Assert.Contains("\"OpenSetupInBrowser\": true", shipped);
    }

    [Fact]
    public void FindXdgOpen_SearchesPath()
    {
        var dir = Directory.CreateTempSubdirectory("xdg-").FullName;
        try
        {
            Assert.Null(SetupBrowser.FindXdgOpen(dir));
            Assert.Null(SetupBrowser.FindXdgOpen(null));
            File.WriteAllText(Path.Combine(dir, "xdg-open"), "");
            Assert.Equal(Path.Combine(dir, "xdg-open"), SetupBrowser.FindXdgOpen("/nonexistent-dir" + Path.PathSeparator + dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void TryOpen_NeverThrows()
    {
        Assert.NotNull(SetupBrowser.TryOpen("http://localhost:28080/setup", SetupBrowserAction.XdgOpen, "/nonexistent/xdg-open"));
        Assert.NotNull(SetupBrowser.TryOpen("http://localhost:28080/setup", SetupBrowserAction.XdgOpen, null));
        Assert.NotNull(SetupBrowser.TryOpen("file:///etc/passwd", SetupBrowserAction.XdgOpen, "/usr/bin/true"));
        Assert.NotNull(SetupBrowser.TryOpen("http://localhost:28080/setup", SetupBrowserAction.None, null));
    }

    [Fact]
    public void TryOpen_PassesOnlyTheUrl()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory("xdg-").FullName;
        try
        {
            var fake = Path.Combine(dir, "xdg-open");
            var outFile = Path.Combine(dir, "out.txt");
            File.WriteAllText(fake, $"#!/bin/sh\nprintf '%s|' \"$@\" > '{outFile}'\n");
            File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Assert.Null(SetupBrowser.TryOpen("http://localhost:28080/setup", SetupBrowserAction.XdgOpen, fake));
            for (var i = 0; i < 50 && !File.Exists(outFile); i++) Thread.Sleep(100);
            Assert.Equal("http://localhost:28080/setup|", File.ReadAllText(outFile));
        }
        finally { Directory.Delete(dir, true); }
    }
}
