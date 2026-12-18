using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Exvs2.Master;
using Exvs2.Master.Auth;
using Exvs2.Master.Protocol;
using Exvs2.Master.Registry;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace MasterServer.Tests;

public sealed class SharedConfigTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new() { UtcNow = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc) };
    private readonly WebApplicationFactory<Program> _f;

    public SharedConfigTests()
    {
        _f = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Master:DataDir", _dir.Path);
            b.UseSetting("Master:AllowPrivateEndpoints", "true");
            b.UseSetting("Master:VerifyEndpoints", "false");
            b.UseSetting("Master:ListRequestsPerMinute", "60");
            b.UseSetting("Master:ListBurst", "30");
            b.ConfigureServices(s => { s.RemoveAll<IClock>(); s.AddSingleton<IClock>(_clock); });
        });
    }

    public void Dispose() { _f.Dispose(); _dir.Dispose(); }

    [Fact]
    public void Catalog_AllowsSharedKeys_AndRejectsSecretsAndLocalInfraKeys()
    {
        Assert.True(SharedConfigCatalog.IsAllowed("OnlineMatching.FillAfterSeconds"));
        Assert.True(SharedConfigCatalog.IsAllowed("ConnectionFilter.QualityFallbackSeconds"));
        Assert.True(SharedConfigCatalog.IsAllowed("NetcodeCheck.MinClientVersion"));
        Assert.True(SharedConfigCatalog.IsAllowed("HookLock.Enabled"));
        Assert.True(SharedConfigCatalog.IsAllowed("LoadBlackList.ThresholdDelayedRtt"));

        // Local-only, secrets, credentials, infrastructure, and Relay.ForwardData must NEVER be allowlisted
        var forbidden = new[]
        {
            "Relay.ForwardData",
            "Relay.SecretFile",
            "Relay.Port",
            "Relay.PublicIp",
            "WebSetup.OperatorPasswordHash",
            "OnlineTag.TagSecret",
            "MasterServer.KeyFile",
            "MasterServer.Url",
            "MasterServer.PublicEndpoint",
            "OnlineMatching.MatchUrl",
            "OnlineMatching.StunHost",
            "OnlineMatching.StunUser",
            "OnlineMatching.StunPass",
            "OnlineMatching.NodeIdStateFile",
            "AutoUpdate.ServiceName",
            "Security.AccessMode",
            "Logs.Directories",
            "StructuredLog.Directory",
            "LmHub.ControlTokenFile",
            "Unknown.Setting",
        };
        foreach (var k in forbidden)
            Assert.False(SharedConfigCatalog.IsAllowed(k), $"Forbidden key must not be allowlisted: {k}");
    }

    [Fact]
    public void Catalog_RejectsOutOfBoundsAndWrongTypes()
    {
        Assert.False(SharedConfigCatalog.TryValidate("OnlineMatching.FillAfterSeconds", JsonSerializer.SerializeToElement(-1.0), out _, out _, out _));
        Assert.False(SharedConfigCatalog.TryValidate("OnlineMatching.FillAfterSeconds", JsonSerializer.SerializeToElement(9999.0), out _, out _, out _));
        Assert.False(SharedConfigCatalog.TryValidate("OnlineMatching.FillAfterSeconds", JsonSerializer.SerializeToElement("15"), out _, out _, out _));
        Assert.False(SharedConfigCatalog.TryValidate("OnlineMatching.FillTimerMode", JsonSerializer.SerializeToElement("InvalidMode"), out _, out _, out _));
        Assert.False(SharedConfigCatalog.TryValidate("OnlineMatching.BenchStrikes", JsonSerializer.SerializeToElement(50), out _, out _, out _));
        Assert.False(SharedConfigCatalog.TryValidate("ConnectionFilter.WidenSteps", JsonSerializer.SerializeToElement(new[] { 10, 20, 30, 40, 50 }), out _, out _, out _));
        Assert.False(SharedConfigCatalog.TryValidate("LoadBlackList.ThresholdDelayedRtt", JsonSerializer.SerializeToElement(10), out _, out _, out _));
        Assert.False(SharedConfigCatalog.TryValidate("NetcodeCheck.MinClientVersion", JsonSerializer.SerializeToElement("0.1.0;rm -rf /"), out _, out _, out _));

        Assert.True(SharedConfigCatalog.TryValidate("onlinematching.filltimermode", JsonSerializer.SerializeToElement("fromfirst"), out var ck, out var norm, out _));
        Assert.Equal("OnlineMatching.FillTimerMode", ck);
        Assert.Equal("FromFirst", norm.GetString());
    }

    [Fact]
    public void Store_FiltersTamperedDiskFile_AndPersistsValidUpdates()
    {
        var path = Path.Combine(_dir.Path, "tampered_shared_config.json");
        File.WriteAllText(path, """
        {
          "schemaVersion": 1,
          "version": 4,
          "values": {
            "OnlineMatching.FillAfterSeconds": 12,
            "Relay.ForwardData": true,
            "WebSetup.OperatorPasswordHash": "leaked-hash",
            "OnlineTag.TagSecret": "leaked-secret",
            "OnlineMatching.BenchStrikes": 999
          }
        }
        """);

        var store = new SharedConfigStore(path, _clock);
        var snap = store.Snapshot();
        Assert.Equal(4, snap.Version);
        Assert.Single(snap.Values);
        Assert.Equal(12.0, snap.Values["OnlineMatching.FillAfterSeconds"].GetDouble());
        Assert.False(snap.Values.ContainsKey("Relay.ForwardData"));
        Assert.False(snap.Values.ContainsKey("WebSetup.OperatorPasswordHash"));
        Assert.False(snap.Values.ContainsKey("OnlineTag.TagSecret"));
        Assert.False(snap.Values.ContainsKey("OnlineMatching.BenchStrikes"));

        var (okBad, errs, _) = store.Replace(new Dictionary<string, JsonElement>
        {
            ["OnlineMatching.FillAfterSeconds"] = JsonSerializer.SerializeToElement(20),
            ["Relay.ForwardData"] = JsonSerializer.SerializeToElement(true),
        });
        Assert.False(okBad);
        Assert.NotEmpty(errs);
        Assert.Equal(4, store.Snapshot().Version);

        var (okGood, _, updated) = store.Replace(new Dictionary<string, JsonElement>
        {
            ["OnlineMatching.FillAfterSeconds"] = JsonSerializer.SerializeToElement(20),
            ["ConnectionFilter.QualityFallbackSeconds"] = JsonSerializer.SerializeToElement(25),
        });
        Assert.True(okGood);
        Assert.Equal(5, updated.Version);
        Assert.Equal(2, updated.Values.Count);
        Assert.Equal(SharedConfigCatalog.ComputeHash(updated.Values), updated.Hash);
    }

    [Fact]
    public async Task Endpoint_ServesAllowlistedSnapshot_SupportsETag304_AndOperatorUpdates()
    {
        var store = _f.Services.GetRequiredService<SharedConfigStore>();
        var (ok, _, _) = store.Replace(new Dictionary<string, JsonElement>
        {
            ["OnlineMatching.FillAfterSeconds"] = JsonSerializer.SerializeToElement(18),
            ["ConnectionFilter.QualityFallback"] = JsonSerializer.SerializeToElement(true),
            ["ConnectionFilter.QualityFallbackSeconds"] = JsonSerializer.SerializeToElement(30),
        });
        Assert.True(ok);

        var c = _f.CreateClient();
        var r1 = await c.GetAsync(MasterSigning.SharedConfigPath);
        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
        Assert.NotNull(r1.Headers.ETag);

        var snap = await r1.Content.ReadFromJsonAsync<SharedConfigSnapshot>(Json);
        Assert.NotNull(snap);
        Assert.Equal(1, snap!.SchemaVersion);
        Assert.Equal(1, snap.Version);
        Assert.Equal(3, snap.Values.Count);
        Assert.Equal(18.0, snap.Values["OnlineMatching.FillAfterSeconds"].GetDouble());
        Assert.Equal("\"" + snap.Hash + "\"", r1.Headers.ETag!.Tag);

        // Conditional GET with matching ETag returns 304
        using var req304 = new HttpRequestMessage(HttpMethod.Get, MasterSigning.SharedConfigPath);
        req304.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("\"" + snap.Hash + "\""));
        var r2 = await c.SendAsync(req304);
        Assert.Equal(HttpStatusCode.NotModified, r2.StatusCode);

        // Operator endpoint requires auth
        var unauth = await c.GetAsync("/api/operator/shared-config");
        Assert.Equal(HttpStatusCode.Forbidden, unauth.StatusCode);

        // Sign in as operator and update shared config
        OperatorAuth.SetPassword(Path.Combine(_dir.Path, "operator.json"), "test-pass-1234");
        using var loginReq = new HttpRequestMessage(HttpMethod.Post, "/api/operator/login")
        {
            Content = new StringContent("{\"password\":\"test-pass-1234\"}", Encoding.UTF8, "application/json"),
        };
        loginReq.Headers.Add(OperatorAuth.CsrfHeader, "1");
        var loginResp = await c.SendAsync(loginReq);
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);

        // Reject disallowed key via operator POST
        using var badPost = new HttpRequestMessage(HttpMethod.Post, "/api/operator/shared-config")
        {
            Content = new StringContent("{\"values\":{\"Relay.ForwardData\":true}}", Encoding.UTF8, "application/json"),
        };
        badPost.Headers.Add(OperatorAuth.CsrfHeader, "1");
        var badResp = await c.SendAsync(badPost);
        Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);

        // Accept valid update via operator POST
        using var goodPost = new HttpRequestMessage(HttpMethod.Post, "/api/operator/shared-config")
        {
            Content = new StringContent("{\"values\":{\"OnlineMatching.FillAfterSeconds\":22,\"HookLock.Enabled\":true}}", Encoding.UTF8, "application/json"),
        };
        goodPost.Headers.Add(OperatorAuth.CsrfHeader, "1");
        var goodResp = await c.SendAsync(goodPost);
        Assert.Equal(HttpStatusCode.OK, goodResp.StatusCode);

        var r3 = await c.GetAsync(MasterSigning.SharedConfigPath);
        var snap3 = await r3.Content.ReadFromJsonAsync<SharedConfigSnapshot>(Json);
        Assert.Equal(2, snap3!.Version);
        Assert.Equal(22.0, snap3.Values["OnlineMatching.FillAfterSeconds"].GetDouble());
        Assert.True(snap3.Values["HookLock.Enabled"].GetBoolean());
        Assert.NotEqual(snap.Hash, snap3.Hash);
    }
}
