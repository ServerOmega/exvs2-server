using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ServerInfinite.Controllers.UI;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using WebUIInfinite.Shared.Dto.Response;
using Xunit;

namespace Server.Tests;

public sealed class OperatorUpdateTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("opupd-").FullName;
    private readonly string _install;

    public OperatorUpdateTests()
    {
        _install = Path.Combine(_root, "app");
        Directory.CreateDirectory(Path.Combine(_install, "Configurations"));
        File.Copy(Path.Combine(ServerJsonStoreTests.RepoRoot(), "Server-Infinite", "Configurations", "server.json"),
            Path.Combine(_install, "Configurations", "server.json"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private OperatorUpdateService Service(
        Func<(int Online, int Searching, int InMatch, int Matches)>? activity = null,
        Func<CancellationToken, Task<string?>>? fetch = null,
        Func<CancellationToken, Task<int>>? run = null,
        Func<IReadOnlyList<string>>? keys = null,
        CardServerConfig? cfg = null)
    {
        cfg ??= new CardServerConfig();
        var store = new ServerJsonStore(Path.Combine(_install, "Configurations", "server.json"));
        return new OperatorUpdateService(Options.Create(cfg), store, NullLogger.Instance, _install, activity, fetch, run, keys);
    }

    private void WriteLog(string text)
    {
        var dir = Path.GetFullPath(_install).TrimEnd('/', '\\') + "-update";
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "update.log"), text);
    }

    private void WriteState(string json)
    {
        var dir = Path.GetFullPath(_install).TrimEnd('/', '\\') + "-update";
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "state.json"), json);
    }

    [Fact]
    public void Log_Lines_Use_Plain_Words()
    {
        Assert.Equal(OperatorUpdateLog.SignatureFailed, OperatorUpdateLog.Problem("REJECTED v0.8.0: signature mismatch. Nothing was installed."));
        Assert.Equal(OperatorUpdateLog.DownloadFailed, OperatorUpdateLog.Problem("download of v0.8.0 failed: timed out"));
        Assert.Equal(OperatorUpdateLog.PlayersOn, OperatorUpdateLog.Problem("waiting: server busy (in match 1, searching 2)"));
        Assert.Equal(OperatorUpdateLog.PermissionDenied, OperatorUpdateLog.Problem("couldn't copy the current build: Access to the path is denied"));
        Assert.Null(OperatorUpdateLog.Problem("up to date: running 0.7.3"));
    }

    [Fact]
    public void Status_Shows_Version_Channel_And_Log()
    {
        WriteState("""{"lastCheckUtc":"2026-12-01T03:00:00Z","history":["2026-12-01T03:00:00Z 0.7.2 -> 0.7.3"]}""");
        WriteLog("[auto-update] 2026-12-01 03:00:00Z up to date: running 0.7.3\n[auto-update] 2026-12-01 03:05:00Z REJECTED v0.8.0: signature mismatch. Nothing was installed.\n");
        var view = Service().View();
        Assert.Equal(BuildInfo.Version, view.Version);
        Assert.Equal(string.IsNullOrEmpty(BuildInfo.Commit) ? "unknown" : BuildInfo.Commit, view.Build);
        Assert.Equal("stable", view.Channel);
        Assert.False(view.Enabled);
        Assert.Equal("2026-12-01 03:00 UTC", view.LastCheckUtc);
        Assert.Null(view.NextCheckUtc);
        Assert.Equal(OperatorUpdateLog.SignatureFailed, view.LastResult);
        Assert.Contains(view.Lines, l => l.Problem == OperatorUpdateLog.SignatureFailed);
        Assert.DoesNotContain(JsonSerializer.Serialize(view), "127.0.0.1", StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckNow_Reads_The_Stable_Release()
    {
        const string feed = """[{"tag_name":"v0.0.1","draft":false,"prerelease":false,"assets":[]},{"tag_name":"v9.9.9","draft":false,"prerelease":true,"assets":[]}]""";
        var view = await Service(fetch: _ => Task.FromResult<string?>(feed)).CheckNow(CancellationToken.None);
        Assert.True(view.LatestKnown);
        Assert.Equal("0.0.1", view.LatestVersion);
        Assert.True(view.UpToDate);
        Assert.NotNull(view.LastCheckUtc);
    }

    [Fact]
    public void UpdateNow_Refuses_When_Unsigned()
    {
        var started = false;
        var svc = Service(keys: () => Array.Empty<string>(), run: _ => { started = true; return Task.FromResult(0); });
        var res = svc.UpdateNow(false);
        Assert.False(res.Started);
        Assert.Equal("unsigned", res.Status);
        Assert.Contains("signing key", res.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(started);
        Assert.False(svc.View().UpdateRunning);
    }

    [Fact]
    public async Task UpdateNow_Refuses_When_Already_Running()
    {
        var gate = new TaskCompletionSource();
        var svc = Service(keys: () => new[] { "test-key" }, run: async _ => { await gate.Task; return 0; });
        var first = svc.UpdateNow(true);
        Assert.True(first.Started);
        var second = svc.UpdateNow(true);
        Assert.False(second.Started);
        Assert.Equal("running", second.Status);
        gate.SetResult();
        for (var i = 0; i < 50 && svc.View().UpdateRunning; i++) await Task.Delay(20);
        Assert.False(svc.View().UpdateRunning);
    }

    [Fact]
    public void UpdateNow_Asks_Before_Restarting_A_Busy_Server()
    {
        var started = false;
        var svc = Service(() => (3, 1, 1, 2), keys: () => new[] { "test-key" }, run: _ => { started = true; return Task.FromResult(0); });
        var res = svc.UpdateNow(false);
        Assert.True(res.NeedsConfirm);
        Assert.False(res.Started);
        Assert.False(started);
        Assert.Equal(3, res.View!.Online);
    }

    [Fact]
    public void Endpoints_Require_A_Password_Session()
    {
        var cfg = new CardServerConfig();
        cfg.WebSetup.OperatorPasswordHash = OperatorPassword.Hash("operator-pass", 20_000);
        var access = new OperatorAccess(Options.Create(cfg));
        var svc = Service(cfg: cfg);
        var denied = Ctl(access, svc, "192.168.1.40");
        Assert.Equal(403, Code(denied.Get()));
        Assert.Null(denied.Get().Value);
        Assert.DoesNotContain(BuildInfo.Version, JsonSerializer.Serialize(denied.Get().Result));
        Assert.Equal(403, Code(denied.Check(CancellationToken.None).GetAwaiter().GetResult()));
        Assert.Equal(403, Code(denied.Run(new OperatorUpdateRunRequest())));
        Assert.Equal(403, Code(denied.Enabled(new OperatorUpdateEnabledRequest { Enabled = true })));

        Assert.Equal(403, Code(Ctl(access, svc, "127.0.0.1").Get()));

        Assert.Equal(OperatorAccess.LoginResult.Ok, access.Login(IPAddress.Parse("192.168.1.40"), "operator-pass", out var session));
        var ok = Ctl(access, svc, "192.168.1.40", session).Get();
        Assert.Equal(200, Code(ok));
        Assert.Equal(BuildInfo.Version, ok.Value!.Version);
        Assert.Equal("stable", ok.Value.Channel);
    }

    private static OperatorUpdateController Ctl(OperatorAccess access, OperatorUpdateService svc, string ip, string? session = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        if (session is not null) ctx.Request.Headers[OperatorAccess.SessionHeader] = session;
        return new OperatorUpdateController(access, svc) { ControllerContext = new ControllerContext { HttpContext = ctx } };
    }

    private static int Code<T>(ActionResult<T> result) => result.Result is ObjectResult o ? o.StatusCode ?? 200 : 200;
}
