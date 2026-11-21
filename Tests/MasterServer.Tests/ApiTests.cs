using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Exvs2.Master;
using Exvs2.Master.Auth;
using Exvs2.Master.Protocol;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace MasterServer.Tests;

/// <summary>HTTP-level tests against the real app (TestServer). TestServer requests come from no remote address, so
/// they are not loopback operators.</summary>
public sealed class ApiTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new() { UtcNow = DateTime.UtcNow };
    private readonly WebApplicationFactory<Program> _f;

    public ApiTests()
    {
        _f = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Master:DataDir", _dir.Path);
            b.UseSetting("Master:AllowPrivateEndpoints", "true");
            b.UseSetting("Master:VerifyEndpoints", "false");
            b.UseSetting("Master:ListCacheSeconds", "0");
            b.UseSetting("Master:ListRequestsPerMinute", "5");
            b.UseSetting("Master:ListBurst", "5");
            b.UseSetting("Master:HeartbeatsPerMinutePerServer", "60");
            b.UseSetting("Master:HeartbeatBurstPerServer", "3");
            b.ConfigureServices(s => { s.RemoveAll<IClock>(); s.AddSingleton<IClock>(_clock); });
        });
    }

    public void Dispose() { _f.Dispose(); _dir.Dispose(); }

    private KeyStore.Issued Issue(string label = "test") => _f.Services.GetRequiredService<KeyStore>().Add(label);

    private HttpRequestMessage Signed(KeyStore.Issued issued, string path, object body, Action<HttpRequestMessage>? tweak = null)
    {
        MasterSigning.TryParseCredential(issued.Credential, out var id, out var key);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body);
        var ts = new DateTimeOffset(_clock.UtcNow).ToUnixTimeSeconds();
        var nonce = MasterSigning.NewNonce();
        var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(bytes) };
        req.Content.Headers.ContentType = new("application/json");
        req.Headers.Add(MasterSigning.HeaderServer, id);
        req.Headers.Add(MasterSigning.HeaderTimestamp, ts.ToString());
        req.Headers.Add(MasterSigning.HeaderNonce, nonce);
        req.Headers.Add(MasterSigning.HeaderSignature, MasterSigning.Sign(key, "POST", path, ts, nonce, bytes));
        tweak?.Invoke(req);
        return req;
    }

    private static HeartbeatRequest Hb(string name, string ep, int online = 1) =>
        new() { Name = name, Endpoint = ep, Region = "US-West", Version = "0.7.0+abc1234", GameVersion = "IB-1.13-b106547", Online = online,
            Lms = { new LmSummary { Id = "main", Name = "Main", MaxCabs = 8 } } };

    [Fact]
    public async Task Heartbeat_then_public_list_then_deregister()
    {
        var c = _f.CreateClient();
        var k = Issue("LA");
        var res = await c.SendAsync(Signed(k, MasterSigning.HeartbeatPath, Hb("LA Main", "http://127.0.0.1:28080", 4)));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var reply = await res.Content.ReadFromJsonAsync<HeartbeatReply>();
        Assert.True(reply!.Ok);
        Assert.Equal(k.Id, reply.ServerId);
        Assert.Equal(30, reply.HeartbeatSeconds);

        var list = await c.GetFromJsonAsync<ServerListReply>("/api/v1/servers");
        var row = Assert.Single(list!.Servers);
        Assert.Equal("LA Main", row.Name);
        Assert.Equal(4, row.Online);
        Assert.Equal("http://127.0.0.1:28080/match", row.MatchUrl);
        Assert.Equal("main", Assert.Single(row.Lms).Id);

        var one = await c.GetAsync("/api/v1/servers/" + k.Id);
        Assert.Equal(HttpStatusCode.OK, one.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(Signed(k, MasterSigning.DeregisterPath, new { }))).StatusCode);
        list = await c.GetFromJsonAsync<ServerListReply>("/api/v1/servers");
        Assert.Empty(list!.Servers);
    }

    [Fact]
    public async Task Unsigned_tampered_and_replayed_heartbeats_are_refused()
    {
        var c = _f.CreateClient();
        var k = Issue();
        var unsigned = new HttpRequestMessage(HttpMethod.Post, MasterSigning.HeartbeatPath) { Content = JsonContent.Create(Hb("X", "http://127.0.0.1:1")) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.SendAsync(unsigned)).StatusCode);

        var tampered = Signed(k, MasterSigning.HeartbeatPath, Hb("X", "http://127.0.0.1:1"));
        tampered.Content = new StringContent(JsonSerializer.Serialize(Hb("Evil", "http://127.0.0.1:1")), Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.SendAsync(tampered)).StatusCode);

        var ok = Signed(k, MasterSigning.HeartbeatPath, Hb("X", "http://127.0.0.1:1"));
        var copy = new HttpRequestMessage(HttpMethod.Post, MasterSigning.HeartbeatPath) { Content = new ByteArrayContent(await ok.Content!.ReadAsByteArrayAsync()) };
        foreach (var h in ok.Headers) copy.Headers.TryAddWithoutValidation(h.Key, h.Value);
        copy.Content.Headers.ContentType = new("application/json");
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(ok)).StatusCode);
        var replay = await c.SendAsync(copy);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Contains("replay", await replay.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Disabled_key_gets_403_and_disappears_from_list()
    {
        var c = _f.CreateClient();
        var k = Issue();
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(Signed(k, MasterSigning.HeartbeatPath, Hb("X", "http://127.0.0.1:2")))).StatusCode);
        _f.Services.GetRequiredService<KeyStore>().SetEnabled(k.Id, false);
        Assert.Empty((await c.GetFromJsonAsync<ServerListReply>("/api/v1/servers"))!.Servers);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.SendAsync(Signed(k, MasterSigning.HeartbeatPath, Hb("X", "http://127.0.0.1:2")))).StatusCode);
    }

    [Fact]
    public async Task Stale_server_expires_from_the_list()
    {
        var c = _f.CreateClient();
        var k = Issue();
        await c.SendAsync(Signed(k, MasterSigning.HeartbeatPath, Hb("X", "http://127.0.0.1:3")));
        Assert.Single((await c.GetFromJsonAsync<ServerListReply>("/api/v1/servers"))!.Servers);
        _clock.Advance(96);
        Assert.Empty((await c.GetFromJsonAsync<ServerListReply>("/api/v1/servers"))!.Servers);
    }

    [Fact]
    public async Task Bad_body_and_bad_endpoint_get_400()
    {
        var c = _f.CreateClient();
        var k = Issue();
        Assert.Equal(HttpStatusCode.BadRequest, (await c.SendAsync(Signed(k, MasterSigning.HeartbeatPath, "not an object"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.SendAsync(Signed(k, MasterSigning.HeartbeatPath, Hb("X", "ftp://x")))).StatusCode);
    }

    [Fact]
    public async Task Oversized_body_gets_413()
    {
        var c = _f.CreateClient();
        var k = Issue();
        var big = Hb("X", "http://127.0.0.1:4");
        big.Description = new string('a', 40000);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await c.SendAsync(Signed(k, MasterSigning.HeartbeatPath, big))).StatusCode);
    }

    [Fact]
    public async Task Per_server_heartbeat_rate_limit()
    {
        var c = _f.CreateClient();
        var k = Issue();
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++) codes.Add((await c.SendAsync(Signed(k, MasterSigning.HeartbeatPath, Hb("X", "http://127.0.0.1:5")))).StatusCode);
        Assert.Equal(3, codes.Count(x => x == HttpStatusCode.OK));
        Assert.Contains((HttpStatusCode)429, codes);
    }

    [Fact]
    public async Task Public_list_is_rate_limited_and_allows_cors()
    {
        var c = _f.CreateClient();
        var first = await c.GetAsync("/api/v1/servers");
        Assert.Equal("*", first.Headers.GetValues("Access-Control-Allow-Origin").Single());
        var codes = new List<HttpStatusCode> { first.StatusCode };
        for (var i = 0; i < 6; i++) codes.Add((await c.GetAsync("/api/v1/servers")).StatusCode);
        Assert.Equal(5, codes.Count(x => x == HttpStatusCode.OK));
        Assert.Equal((HttpStatusCode)429, codes.Last());
    }

    [Fact]
    public async Task Repeated_auth_failures_get_throttled()
    {
        var c = _f.CreateClient();
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 12; i++)
        {
            var r = new HttpRequestMessage(HttpMethod.Post, MasterSigning.HeartbeatPath) { Content = JsonContent.Create(new { }) };
            r.Headers.Add(MasterSigning.HeaderServer, "srv-guess");
            codes.Add((await c.SendAsync(r)).StatusCode);
        }
        Assert.Equal((HttpStatusCode)429, codes.Last());
    }

    [Fact]
    public async Task Operator_api_needs_login_and_csrf_header()
    {
        var c = _f.CreateClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync("/api/operator/state")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("/api/operator/keys", new { label = "x" })).StatusCode);

        OperatorAuth.SetPassword(Path.Combine(_dir.Path, "operator.json"), "a long operator password");
        var noCsrf = await c.PostAsJsonAsync("/api/operator/login", new { password = "a long operator password" });
        Assert.Equal(HttpStatusCode.Forbidden, noCsrf.StatusCode);

        var bad = new HttpRequestMessage(HttpMethod.Post, "/api/operator/login") { Content = JsonContent.Create(new { password = "nope" }) };
        bad.Headers.Add(OperatorAuth.CsrfHeader, "1");
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.SendAsync(bad)).StatusCode);

        var login = new HttpRequestMessage(HttpMethod.Post, "/api/operator/login") { Content = JsonContent.Create(new { password = "a long operator password" }) };
        login.Headers.Add(OperatorAuth.CsrfHeader, "1");
        var lr = await c.SendAsync(login);
        Assert.Equal(HttpStatusCode.OK, lr.StatusCode);
        var cookie = lr.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(OperatorAuth.Cookie));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);

        var state = new HttpRequestMessage(HttpMethod.Get, "/api/operator/state");
        state.Headers.Add("Cookie", cookie.Split(';')[0]);
        var sr = await c.SendAsync(state);
        Assert.Equal(HttpStatusCode.OK, sr.StatusCode);
        var text = await sr.Content.ReadAsStringAsync();
        Assert.DoesNotContain("\"key\"", text);   // never the secret

        var add = new HttpRequestMessage(HttpMethod.Post, "/api/operator/keys") { Content = JsonContent.Create(new { label = "France" }) };
        add.Headers.Add("Cookie", cookie.Split(';')[0]);
        add.Headers.Add(OperatorAuth.CsrfHeader, "1");
        var ar = await c.SendAsync(add);
        Assert.Equal(HttpStatusCode.OK, ar.StatusCode);
        var issued = await ar.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(MasterSigning.TryParseCredential(issued.GetProperty("credential").GetString(), out var id, out _));
        Assert.Equal("France", _f.Services.GetRequiredService<KeyStore>().Find(id)!.Label);
    }
}
