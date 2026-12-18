using System.Net;
using System.Text;
using System.Text.Json;
using Exvs2.Master.Protocol;
using ServerInfinite.MasterList;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using Xunit;

namespace Server.Tests;

public sealed class MasterConfigSyncTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "exvs2-mcs-test-" + Guid.NewGuid().ToString("N")[..8]);

    public MasterConfigSyncTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> OnSend { get; set; } =
            _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        public int CallCount { get; private set; }
        public string? LastIfNoneMatch { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            LastIfNoneMatch = request.Headers.IfNoneMatch.FirstOrDefault()?.Tag;
            return Task.FromResult(OnSend(request));
        }
    }

    private static HttpResponseMessage JsonResp(object payload, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };

    private string WriteServerJson(string json)
    {
        var path = Path.Combine(_dir, "server.json");
        File.WriteAllText(path, json, new UTF8Encoding(false));
        return path;
    }

    [Fact]
    public void DefaultConfig_HasSyncConfigEnabledByDefault()
    {
        var m = new MasterServerConfigurations();
        Assert.True(m.SyncConfig);
        Assert.Equal(60, m.ConfigSyncSeconds);

        var repoServerJson = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Server-Infinite", "Configurations", "server.json"));
        if (File.Exists(repoServerJson))
        {
            var cfg = ServerJsonStore.Bind(File.ReadAllText(repoServerJson));
            Assert.NotNull(cfg);
            Assert.True(cfg!.MasterServer.SyncConfig);
        }
    }

    [Fact]
    public async Task NoMasterUrl_IsCleanNoOp()
    {
        var local = new CardServerConfig();
        local.OnlineMatching.FillAfterSeconds = 17;
        local.MasterServer.Url = "";
        local.MasterServer.SyncConfig = true;

        var live = new CardServerConfig();
        live.OnlineMatching.FillAfterSeconds = 17;
        var mm = new Matchmaker(17, true, 15);
        var handler = new StubHandler();
        using var http = new HttpClient(handler);
        using var svc = new MasterConfigSyncService(() => local, live, mm, http, _dir);

        await svc.SyncOnceAsync();

        Assert.Equal(0, handler.CallCount);
        Assert.Equal("no_master", svc.Current.Phase);
        Assert.True(svc.Current.Enabled);
        Assert.Equal(17, live.OnlineMatching.FillAfterSeconds);
        Assert.Equal(17, mm.FillAfter);
    }

    [Fact]
    public async Task Sync_AppliesAllowlistedValues_IgnoresDisallowedAndOutOfBounds_AndPreservesLocalSecrets()
    {
        var local = new CardServerConfig();
        local.MasterServer.Url = "https://master.example.test";
        local.MasterServer.SyncConfig = true;
        local.OnlineMatching.FillAfterSeconds = 15;
        local.OnlineMatching.MatchUrl = "http://local.example:28080/match";
        local.ConnectionFilter.QualityFallbackSeconds = 30;
        local.Relay.ForwardData = false;
        local.OnlineTag.TagSecret = "super-secret-tag";
        local.WebSetup.OperatorPasswordHash = "pbkdf2-local-hash";
        local.AutoUpdate.ServiceName = "local-exvs2-svc";

        var live = new CardServerConfig();
        SharedConfigApplier.CopyAllowedValues(local, live);
        live.OnlineMatching.MatchUrl = local.OnlineMatching.MatchUrl;
        live.Relay.ForwardData = false;
        live.OnlineTag.TagSecret = local.OnlineTag.TagSecret;
        live.WebSetup.OperatorPasswordHash = local.WebSetup.OperatorPasswordHash;
        live.AutoUpdate.ServiceName = local.AutoUpdate.ServiceName;

        var mm = new Matchmaker(15, true, 15);
        var values = new Dictionary<string, JsonElement>
        {
            ["OnlineMatching.FillAfterSeconds"] = JsonSerializer.SerializeToElement(24.0),
            ["OnlineMatching.MinimizeHumanWait"] = JsonSerializer.SerializeToElement(false),
            ["ConnectionFilter.QualityFallbackSeconds"] = JsonSerializer.SerializeToElement(45.0),
            ["NetcodeCheck.RequireNetcodeActive"] = JsonSerializer.SerializeToElement(true),
            ["NetcodeCheck.MinClientVersion"] = JsonSerializer.SerializeToElement("0.1.0-pre.17"),
            ["HookLock.Enabled"] = JsonSerializer.SerializeToElement(true),
            ["LoadBlackList.ThresholdDelayedRtt"] = JsonSerializer.SerializeToElement(250),
            // Disallowed / dangerous / out-of-bounds keys that MUST be ignored:
            ["Relay.ForwardData"] = JsonSerializer.SerializeToElement(true),
            ["OnlineTag.TagSecret"] = JsonSerializer.SerializeToElement("stolen"),
            ["WebSetup.OperatorPasswordHash"] = JsonSerializer.SerializeToElement("pwned"),
            ["OnlineMatching.MatchUrl"] = JsonSerializer.SerializeToElement("http://evil.example"),
            ["AutoUpdate.ServiceName"] = JsonSerializer.SerializeToElement("evil-svc"),
            ["OnlineMatching.BenchStrikes"] = JsonSerializer.SerializeToElement(9999),
            ["Unknown.Key"] = JsonSerializer.SerializeToElement("nope"),
        };
        var clean = SharedConfigCatalog.FilterAndValidate(values, out _);
        var snap = new SharedConfigSnapshot
        {
            SchemaVersion = 1,
            Version = 7,
            Hash = SharedConfigCatalog.ComputeHash(clean),
            UpdatedAtUtc = new DateTime(2026, 12, 17, 15, 0, 0, DateTimeKind.Utc),
            Values = values,
        };

        var handler = new StubHandler { OnSend = _ => JsonResp(snap) };
        using var http = new HttpClient(handler);
        using var svc = new MasterConfigSyncService(() => local, live, mm, http, _dir);

        await svc.SyncOnceAsync();

        var st = svc.Current;
        Assert.Equal("ok", st.Phase);
        Assert.Equal(7, st.Version);
        Assert.Equal(snap.Hash, st.Hash);
        Assert.Equal(7, st.AppliedKeys.Count);
        Assert.Equal(7, st.IgnoredKeys.Count);

        // Allowlisted keys applied to both live CardServerConfig and live Matchmaker
        Assert.Equal(24.0, live.OnlineMatching.FillAfterSeconds);
        Assert.Equal(24.0, mm.FillAfter);
        Assert.False(live.OnlineMatching.MinimizeHumanWait);
        Assert.False(mm.MinimizeHumanWait);
        Assert.Equal(45.0, live.ConnectionFilter.QualityFallbackSeconds);
        Assert.Equal(45.0, mm.QualityFallbackSeconds);
        Assert.True(live.NetcodeCheck.RequireNetcodeActive);
        Assert.True(mm.RequireNetcodeActive);
        Assert.Equal("0.1.0-pre.17", live.NetcodeCheck.MinClientVersion);
        Assert.Equal("0.1.0-pre.17", mm.MinClientVersion);
        Assert.True(live.HookLock.Enabled);
        Assert.True(mm.HookLockEnabled);
        Assert.Equal(250u, live.LoadBlackList.ThresholdDelayedRtt);

        // Local-only / secret / infrastructure keys completely untouched
        Assert.False(live.Relay.ForwardData);
        Assert.Equal("super-secret-tag", live.OnlineTag.TagSecret);
        Assert.Equal("pbkdf2-local-hash", live.WebSetup.OperatorPasswordHash);
        Assert.Equal("http://local.example:28080/match", live.OnlineMatching.MatchUrl);
        Assert.Equal("local-exvs2-svc", live.AutoUpdate.ServiceName);

        // Second sync sends If-None-Match and handles 304 Not Modified cleanly
        handler.OnSend = _ => new HttpResponseMessage(HttpStatusCode.NotModified);
        await svc.SyncOnceAsync();
        Assert.Equal("\"" + snap.Hash + "\"", handler.LastIfNoneMatch);
        Assert.Equal("ok", svc.Current.Phase);
        Assert.Equal(24.0, mm.FillAfter);
    }

    [Fact]
    public async Task OptOut_StopsSyncing_AndRevertsImmediatelyToLocalServerJson()
    {
        var serverJsonPath = WriteServerJson("""
        {
          "CardServerConfig": {
            "OnlineMatching": { "FillAfterSeconds": 11 },
            "ConnectionFilter": { "QualityFallbackSeconds": 22 },
            "MasterServer": { "Url": "https://master.example.test", "SyncConfig": true }
          }
        }
        """);
        var store = new ServerJsonStore(serverJsonPath);
        var live = store.ReadConfig();
        var mm = new Matchmaker(live.OnlineMatching.FillAfterSeconds, true, 15)
        {
            QualityFallbackSeconds = live.ConnectionFilter.QualityFallbackSeconds,
        };

        var snap = new SharedConfigSnapshot
        {
            SchemaVersion = 1,
            Version = 3,
            Hash = "abc123",
            Values = new Dictionary<string, JsonElement>
            {
                ["OnlineMatching.FillAfterSeconds"] = JsonSerializer.SerializeToElement(42.0),
                ["ConnectionFilter.QualityFallbackSeconds"] = JsonSerializer.SerializeToElement(55.0),
            },
        };
        var handler = new StubHandler { OnSend = _ => JsonResp(snap) };
        using var http = new HttpClient(handler);
        using var sync = new MasterConfigSyncService(() => store.ReadConfig(), live, mm, http, _dir);

        // Initial sync applies master values without clobbering server.json
        await sync.SyncOnceAsync();
        Assert.Equal(42.0, live.OnlineMatching.FillAfterSeconds);
        Assert.Equal(42.0, mm.FillAfter);
        Assert.Equal(55.0, mm.QualityFallbackSeconds);
        Assert.Equal(11.0, store.ReadConfig().OnlineMatching.FillAfterSeconds);

        // Operator opts out via MasterServerService.ToggleConfigSync(false)
        using var pub = new MasterPublisher(new FakeHbSource(store), http, _dir);
        var msSvc = new MasterServerService(store, new FakeHbSource(store), pub, _dir, null, sync);
        var toggleResp = msSvc.ToggleConfigSync(false, isLoopback: true);
        Assert.True(toggleResp.Success);
        Assert.False(toggleResp.View!.SyncConfig);
        Assert.Equal("off", toggleResp.View.ConfigSync.Phase);

        // Live CardServerConfig and Matchmaker reverted immediately to local server.json values!
        Assert.Equal(11.0, live.OnlineMatching.FillAfterSeconds);
        Assert.Equal(11.0, mm.FillAfter);
        Assert.Equal(22.0, live.ConnectionFilter.QualityFallbackSeconds);
        Assert.Equal(22.0, mm.QualityFallbackSeconds);

        // Subsequent SyncOnceAsync makes zero HTTP requests while opted out
        var callsBefore = handler.CallCount;
        await sync.SyncOnceAsync();
        Assert.Equal(callsBefore, handler.CallCount);
        Assert.Equal("off", sync.Current.Phase);
    }

    [Fact]
    public async Task UnreachableOrMalformedMaster_FallsBackSafelyWithoutDisruptingMatchmaking()
    {
        var local = new CardServerConfig();
        local.MasterServer.Url = "https://master.example.test";
        local.MasterServer.SyncConfig = true;
        local.OnlineMatching.FillAfterSeconds = 14;

        var live = new CardServerConfig();
        live.OnlineMatching.FillAfterSeconds = 14;
        var mm = new Matchmaker(14, true, 15);

        // 1. Unreachable on first sync -> error state, local config intact
        var handler = new StubHandler { OnSend = _ => throw new HttpRequestException("connection refused") };
        using var http = new HttpClient(handler);
        using var svc = new MasterConfigSyncService(() => local, live, mm, http, _dir);

        await svc.SyncOnceAsync();
        Assert.Equal("error", svc.Current.Phase);
        Assert.NotNull(svc.Current.LastError);
        Assert.Equal(14, live.OnlineMatching.FillAfterSeconds);
        Assert.Equal(14, mm.FillAfter);

        // 2. Malformed JSON -> still safe, local config intact
        handler.OnSend = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{not valid json", Encoding.UTF8, "application/json") };
        await svc.SyncOnceAsync();
        Assert.Equal("error", svc.Current.Phase);
        Assert.Equal(14, mm.FillAfter);

        // 3. Valid sync succeeds -> applies 29s and writes disk cache
        var snap = new SharedConfigSnapshot
        {
            SchemaVersion = 1,
            Version = 2,
            Hash = "deadbeef",
            Values = new Dictionary<string, JsonElement>
            {
                ["OnlineMatching.FillAfterSeconds"] = JsonSerializer.SerializeToElement(29.0),
            },
        };
        handler.OnSend = _ => JsonResp(snap);
        await svc.SyncOnceAsync();
        Assert.Equal("ok", svc.Current.Phase);
        Assert.Equal(29, mm.FillAfter);

        // 4. Master later returns HTTP 503 -> falls back cleanly to last-synced 29s
        handler.OnSend = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        await svc.SyncOnceAsync();
        Assert.Equal("fallback", svc.Current.Phase);
        Assert.Equal(29, mm.FillAfter);
        Assert.NotNull(svc.Current.LastError);

        // 5. Fresh service instance on restart when master is still down -> loads disk cache fallback!
        var live2 = new CardServerConfig();
        live2.OnlineMatching.FillAfterSeconds = 14;
        var mm2 = new Matchmaker(14, true, 15);
        using var svc2 = new MasterConfigSyncService(() => local, live2, mm2, http, _dir);
        await svc2.SyncOnceAsync();
        Assert.Equal("fallback", svc2.Current.Phase);
        Assert.Equal(29, mm2.FillAfter);
    }

    private sealed class FakeHbSource(ServerJsonStore store) : IMasterHeartbeatSource
    {
        public CardServerConfig Config() => store.ReadConfig();
        public MatchmakerStatusReply Status() => new("exvs2", "test", 0, 0, 0, 0, DateTime.UtcNow, 0);
        public IReadOnlyList<LmSummary> PublicLms() => Array.Empty<LmSummary>();
    }
}
