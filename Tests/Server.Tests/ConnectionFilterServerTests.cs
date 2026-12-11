using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ServerInfinite.Controllers;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

// [exvs2-lobbies 2026-11-20] Connection filter: presence reply + real UDP link probes on loopback.
public class ConnectionFilterServerTests
{
    private static JsonElement Json(IActionResult r) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public void PresenceReplyIsUnchangedWhenTheFilterIsOff()
    {
        var store = new PlayerPresenceStore();
        var svc = new ConnectionFilterService(store, new ConnectionFilterConfigurations());
        var j = Json(new PresenceController(store, svc).Post(new PresenceReport { PilotId = 4, Connection = "wired", ConnFilter = "wired-only" }));
        Assert.True(j.GetProperty("ok").GetBoolean());
        // [2026-12-10 bars] with bars shown (the default) the reply now carries a probe session so bars can be measured;
        // with bars hidden it is unchanged (see BarsMeasuredServerTests)
        Assert.True(j.TryGetProperty("probe", out _));
        // [2026-11-20 quality] says "this server doesn't use filters" explicitly (Client bug 5)
        Assert.False(j.GetProperty("connFilter").GetProperty("enabled").GetBoolean());
        Assert.Equal(400, Assert.IsType<BadRequestResult>(new PresenceController(store, svc).Post(new PresenceReport())).StatusCode);
    }

    [Fact]
    public void PresenceReplyCarriesSessionAndStatusButNoAddresses()
    {
        var store = new PlayerPresenceStore();
        var svc = new ConnectionFilterService(store, new ConnectionFilterConfigurations { Enabled = true });
        var c = new PresenceController(store, svc);
        var j = Json(c.Post(new PresenceReport { PilotId = 4, Connection = "wired", ConnFilter = "wired-only" }));
        var session = j.GetProperty("probe").GetProperty("session").GetString()!;
        Assert.Equal(32, session.Length);
        Assert.Equal(28091, j.GetProperty("probe").GetProperty("port").GetInt32());
        var conn = j.GetProperty("connection");
        Assert.Equal("wired", conn.GetProperty("reported").GetString());
        Assert.Equal("unknown", conn.GetProperty("effective").GetString());   // not verified yet
        Assert.Equal("wired-only", conn.GetProperty("pref").GetString());
        // the same session comes back while it is alive; a made-up one is replaced
        Assert.Equal(session, Json(c.Post(new PresenceReport { PilotId = 4, ProbeSession = session })).GetProperty("probe").GetProperty("session").GetString());
        Assert.NotEqual("00112233445566778899aabbccddeeff",
            Json(c.Post(new PresenceReport { PilotId = 4, ProbeSession = "00112233445566778899aabbccddeeff" })).GetProperty("probe").GetProperty("session").GetString());
        var text = j.ToString();
        Assert.DoesNotContain("127.0.0.1", text);
        Assert.DoesNotContain("pilot", text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A fake Client: hello every second, echoes every ping after <paramref name="delayMs"/>.</summary>
    private static async Task EchoAsync(int port, string session, Func<int> delayMs, TimeSpan run)
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var to = new IPEndPoint(IPAddress.Loopback, port);
        var token = Convert.FromHexString(session);
        using var cts = new CancellationTokenSource(run);
        var hello = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                await udp.SendAsync(LinkProbeStore.Packet(LinkProbeStore.Hello, token, 0), to);
                try { await Task.Delay(1000, cts.Token); } catch (OperationCanceledException) { }
            }
        });
        while (!cts.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await udp.ReceiveAsync(cts.Token); } catch (OperationCanceledException) { break; }
            if (!LinkProbeStore.TryParse(r.Buffer, out var type, out _, out var nonce) || type != LinkProbeStore.Ping) continue;
            var d = delayMs();
            _ = Task.Run(async () =>
            {
                if (d > 0) await Task.Delay(d);
                try { await udp.SendAsync(LinkProbeStore.Packet(LinkProbeStore.Pong, token, nonce), to); } catch (ObjectDisposedException) { }
            });
        }
        await hello;
    }

    [Fact]
    public async Task UdpProbesVerifyAStableEchoAndDowngradeAJitteryOne()
    {
        var cfg = new CardServerConfig();
        cfg.ConnectionFilter.Enabled = true;
        cfg.ConnectionFilter.Probe = new LinkProbeConfigurations { Port = 0, IntervalMs = 40, MinSamples = 40, WindowSeconds = 10, MaxJitterMs = 5, MaxSpikeMs = 30 };
        var store = new PlayerPresenceStore();
        var svc = new ConnectionFilterService(store, cfg.ConnectionFilter);
        var server = new LinkProbeServer(svc, Options.Create(cfg), NullLogger<LinkProbeServer>.Instance);
        using var cts = new CancellationTokenSource();
        await server.StartAsync(cts.Token);
        try
        {
            for (var i = 0; i < 50 && server.BoundPort == 0; i++) await Task.Delay(20);
            Assert.NotEqual(0, server.BoundPort);
            var c = new PresenceController(store, svc);
            var steady = Json(c.Post(new PresenceReport { PilotId = 1, Connection = "wired" })).GetProperty("probe").GetProperty("session").GetString()!;
            var jittery = Json(c.Post(new PresenceReport { PilotId = 2, Connection = "wired" })).GetProperty("probe").GetProperty("session").GetString()!;
            var rnd = new Random(9);
            await Task.WhenAll(
                EchoAsync(server.BoundPort, steady, () => 0, TimeSpan.FromSeconds(3.5)),
                EchoAsync(server.BoundPort, jittery, () => { lock (rnd) return rnd.Next(0, 60); }, TimeSpan.FromSeconds(3.5)));
            var now = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
            var s1 = svc.Status(1, now);
            var s2 = svc.Status(2, now);
            Assert.True(s1.Samples >= 40, $"samples {s1.Samples}");
            Assert.Equal("stable", s1.Probe);
            Assert.Equal("wired", s1.Effective);
            Assert.Equal("wireless-like", s2.Probe);
            Assert.Equal("unknown", s2.Effective);
        }
        finally
        {
            cts.Cancel();
            await server.StopAsync(CancellationToken.None);
        }
    }
}
