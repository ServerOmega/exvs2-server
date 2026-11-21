// exvs2-lobbies 2026-11-20 federation F3: masters keep self-signed server descriptors (heartbeats + gossip).
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.Master;
using Exvs2.Master.Auth;
using Exvs2.Master.Protocol;
using Exvs2.Master.Registry;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MasterServer.Tests;

public sealed class DescriptorTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new() { UtcNow = DateTime.UtcNow };
    private readonly WebApplicationFactory<Program> _f;

    public DescriptorTests()
    {
        _f = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Master:DataDir", _dir.Path);
            b.UseSetting("Master:AllowPrivateEndpoints", "true");
            b.UseSetting("Master:VerifyEndpoints", "false");
            b.UseSetting("Master:ListCacheSeconds", "0");
            b.UseSetting("Master:HeartbeatsPerMinutePerServer", "60");
            b.UseSetting("Master:HeartbeatBurstPerServer", "10");
            b.ConfigureServices(s => { s.RemoveAll<IClock>(); s.AddSingleton<IClock>(_clock); });
        });
    }

    public void Dispose() { _f.Dispose(); _dir.Dispose(); }

    private DateTimeOffset Now => new(_clock.UtcNow, TimeSpan.Zero);

    private static JsonObject Desc(FedKey k, long seq, DateTimeOffset issued, string ep = "https://la.example") =>
        FedDescriptor.Build(k, seq, issued, ep, "LA", "0.8.0", "IB-1.13", 101, new[] { FedCaps2.Sign, FedCaps2.Queues }, true);

    private HttpRequestMessage Heartbeat(KeyStore.Issued issued, JsonObject? descriptor)
    {
        MasterSigning.TryParseCredential(issued.Credential, out var id, out var key);
        var hb = new HeartbeatRequest { Name = "LA", Endpoint = "http://127.0.0.1:28080", Region = "US-West", Version = "0.8.0", GameVersion = "IB-1.13", Online = 1, Descriptor = descriptor };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(hb);
        var ts = Now.ToUnixTimeSeconds();
        var nonce = MasterSigning.NewNonce();
        var req = new HttpRequestMessage(HttpMethod.Post, MasterSigning.HeartbeatPath) { Content = new ByteArrayContent(bytes) };
        req.Content.Headers.ContentType = new("application/json");
        req.Headers.Add(MasterSigning.HeaderServer, id);
        req.Headers.Add(MasterSigning.HeaderTimestamp, ts.ToString());
        req.Headers.Add(MasterSigning.HeaderNonce, nonce);
        req.Headers.Add(MasterSigning.HeaderSignature, MasterSigning.Sign(key, "POST", MasterSigning.HeartbeatPath, ts, nonce, bytes));
        return req;
    }

    private static async Task<JsonArray> List(HttpClient c) =>
        (JsonNode.Parse(await c.GetStringAsync(MasterSigning.DescriptorsPath))!["descriptors"] as JsonArray)!;

    [Fact]
    public async Task Heartbeat_descriptor_is_stored_and_listed()
    {
        var c = _f.CreateClient();
        var k = _f.Services.GetRequiredService<KeyStore>().Add("LA");
        using var fed = FedKey.Create();
        Assert.Empty(await List(c));
        var res = await c.SendAsync(Heartbeat(k, Desc(fed, 100, Now)));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Empty((await res.Content.ReadFromJsonAsync<HeartbeatReply>())!.Warnings);
        var one = Assert.Single(await List(c));
        Assert.Equal(fed.ServerId, (string?)one!["serverId"]);
        Assert.True(FedDescriptor.TryVerify(one, Now, out _, out _));   // served exactly as signed
    }

    [Fact]
    public async Task Forged_or_rolled_back_descriptors_are_not_stored()
    {
        var c = _f.CreateClient();
        var k = _f.Services.GetRequiredService<KeyStore>().Add("LA");
        using var fed = FedKey.Create();
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(Heartbeat(k, Desc(fed, 200, Now)))).StatusCode);
        // tampered endpoint: signature breaks -> heartbeat still OK, descriptor refused with a warning
        var evil = Desc(fed, 300, Now);
        evil["endpoint"] = "https://evil.example";
        var res = await c.SendAsync(Heartbeat(k, evil));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains((await res.Content.ReadFromJsonAsync<HeartbeatReply>())!.Warnings, w => w.Contains("descriptor not stored"));
        // older seq (replayed old descriptor) does not replace the newer one
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(Heartbeat(k, Desc(fed, 150, Now, "https://old.example")))).StatusCode);
        var one = Assert.Single(await List(c));
        Assert.Equal(200L, (long?)one!["seq"]);
        Assert.Equal("https://la.example", (string?)one["endpoint"]);
    }

    [Fact]
    public void Store_prunes_expired_and_caps_size()
    {
        var clock = new FakeClock { UtcNow = DateTime.UtcNow };
        var store = new DescriptorStore(clock, () => 10);
        var now = new DateTimeOffset(clock.UtcNow, TimeSpan.Zero);
        var keys = Enumerable.Range(0, 11).Select(_ => FedKey.Create()).ToList();
        for (var i = 0; i < 10; i++) Assert.Equal("stored", store.Offer(Desc(keys[i], 1, now), "t"));
        Assert.Equal("full", store.Offer(Desc(keys[10], 1, now), "t"));
        Assert.Equal("stored", store.Offer(Desc(keys[0], 2, now), "t"));    // an update for a known server is always fine
        Assert.Equal("older", store.Offer(Desc(keys[0], 2, now), "t"));
        clock.Advance(TimeSpan.FromDays(8).TotalSeconds);
        Assert.Empty(store.All());
        Assert.NotEqual("stored", store.Offer(Desc(keys[1], 9, now), "t"));   // expired on arrival
        foreach (var k in keys) k.Dispose();
    }

    private sealed class Opt : IOptionsMonitor<MasterOptions>
    {
        public MasterOptions CurrentValue { get; init; } = new();
        public MasterOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<MasterOptions, string?> listener) => null;
    }

    [Fact]
    public async Task Gossip_pulls_from_peer_masters_and_skips_a_down_one()
    {
        // a peer master (plain HttpListener) and a dead port
        var port = FreePort();
        var dead = FreePort();
        using var fed = FedKey.Create();
        var clock = new FakeClock { UtcNow = DateTime.UtcNow };
        var now = new DateTimeOffset(clock.UtcNow, TimeSpan.Zero);
        var forged = Desc(fed, 5, now);
        forged["name"] = "Evil";
        var body = new JsonObject { ["descriptors"] = new JsonArray(Desc(fed, 4, now), forged) }.ToJsonString();
        using var http = new HttpListener();
        http.Prefixes.Add($"http://127.0.0.1:{port}/");
        http.Start();
        var serve = Task.Run(async () =>
        {
            var ctx = await http.GetContextAsync();
            var b = Encoding.UTF8.GetBytes(ctx.Request.Url!.AbsolutePath == MasterSigning.DescriptorsPath ? body : "{}");
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(b);
            ctx.Response.Close();
        });
        var store = new DescriptorStore(clock, () => 100);
        var g = new GossipService(store, new Opt { CurrentValue = new MasterOptions { GossipPeers = { $"http://127.0.0.1:{dead}", $"http://127.0.0.1:{port}" } } },
            NullLogger<GossipService>.Instance);
        await g.RoundAsync(CancellationToken.None);
        await serve;
        Assert.Equal(1, g.Failures);
        Assert.Equal(1, g.Stored);
        var only = Assert.Single(store.All());
        Assert.Equal(4L, (long?)only["seq"]);        // the forged (higher seq) one was refused
        Assert.Equal("LA", (string?)only["name"]);
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }
}
