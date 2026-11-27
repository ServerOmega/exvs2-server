using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-11-27 security] Built-in STUN: bounded sender map, per-source and global limits, source-port rule.</summary>
public class StunHardeningTests
{
    private static BuiltinStunServer Make(Action<OnlineMatchingConfigurations>? edit = null, Func<double>? clock = null)
    {
        var cfg = new CardServerConfig();
        cfg.OnlineMatching.Enabled = true;
        cfg.OnlineMatching.BuiltinStun = true;
        edit?.Invoke(cfg.OnlineMatching);
        return new BuiltinStunServer(Options.Create(cfg), NullLogger<BuiltinStunServer>.Instance, null, clock);
    }

    [Fact]
    public void PerSourceBurstThenRefill()
    {
        double now = 100;
        var s = Make(o => { o.BuiltinStunPerIpPerMinute = 60; o.BuiltinStunBurst = 5; }, () => now);
        var a = IPAddress.Parse("198.51.100.7");
        for (var i = 0; i < 5; i++) Assert.True(s.Admit(a, 40000));
        Assert.False(s.Admit(a, 40000));
        Assert.True(s.Admit(IPAddress.Parse("198.51.100.8"), 40000));   // another source is not affected
        now += 1.1;                                                      // 1 token per second
        Assert.True(s.Admit(a, 40000));
        Assert.False(s.Admit(a, 40000));
        Assert.Equal(2, s.Dropped);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(53, false)]
    [InlineData(123, false)]
    [InlineData(1023, false)]
    [InlineData(1024, true)]
    [InlineData(61000, true)]
    public void LowSourcePortsAreIgnored(int port, bool ok) =>
        Assert.Equal(ok, Make().Admit(IPAddress.Parse("198.51.100.9"), port));

    [Fact]
    public void MinSourcePortZeroAnswersAnyRealPort()
    {
        var s = Make(o => o.BuiltinStunMinSourcePort = 0);
        Assert.True(s.Admit(IPAddress.Parse("198.51.100.9"), 53));
        Assert.False(s.Admit(IPAddress.Parse("198.51.100.9"), 0));
    }

    [Fact]
    public void GlobalLimitCapsAllSources()
    {
        double now = 5;
        var s = Make(o => { o.BuiltinStunGlobalPerSecond = 3; o.BuiltinStunPerIpPerMinute = 0; }, () => now);
        var ok = 0;
        for (var i = 0; i < 50; i++) if (s.Admit(IPAddress.Parse($"203.0.113.{i + 1}"), 50000)) ok++;
        Assert.Equal(6, ok);   // burst = 2 x per second
    }

    [Fact]
    public void SeenMapStaysBounded()
    {
        var s = Make();
        var t = DateTime.UtcNow;
        for (var i = 0; i < BuiltinStunServer.MaxSeen * 3; i++) s.NoteSeen($"10.{i >> 16 & 255}.{i >> 8 & 255}.{i & 255}:{1024 + i % 60000}", t);
        Assert.True(s.SeenCount <= BuiltinStunServer.MaxSeen);
        Assert.True(s.NoteSeen("192.0.2.1:5000", t));
        Assert.False(s.NoteSeen("192.0.2.1:5000", t.AddSeconds(10)));   // once a minute per sender
        Assert.True(s.NoteSeen("192.0.2.1:5000", t.AddSeconds(61)));
    }

    [Fact]
    public async Task LiveServerStopsAnsweringAFlood()
    {
        var port = FreeUdpPortPair();
        var s = Make(o =>
        {
            o.BuiltinStunPort = (uint)port; o.BuiltinStunAltPort = (uint)port + 1; o.StunHost = "127.0.0.1";
            o.BuiltinStunPerIpPerMinute = 60; o.BuiltinStunBurst = 4;
        });
        using var cts = new CancellationTokenSource();
        await s.StartAsync(cts.Token);
        try
        {
            await Task.Delay(300);
            using var c = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var req = new byte[20];
            req[1] = 0x01; req[4] = 0x21; req[5] = 0x12; req[6] = 0xA4; req[7] = 0x42;
            for (var i = 0; i < 30; i++) { req[19] = (byte)i; await c.SendAsync(req, req.Length, new IPEndPoint(IPAddress.Loopback, port)); }
            var got = 0;
            while (true)
            {
                var r = c.ReceiveAsync();
                if (await Task.WhenAny(r, Task.Delay(500)) != r) break;
                Assert.Equal(0x0101, (r.Result.Buffer[0] << 8) | r.Result.Buffer[1]);
                got++;
            }
            Assert.Equal(4, got);
            Assert.True(s.Dropped >= 26);
        }
        finally { cts.Cancel(); await s.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task TruncatedRequestGetsNoReply()
    {
        var port = FreeUdpPortPair();
        var s = Make(o => { o.BuiltinStunPort = (uint)port; o.BuiltinStunAltPort = (uint)port + 1; o.StunHost = "127.0.0.1"; });
        using var cts = new CancellationTokenSource();
        await s.StartAsync(cts.Token);
        try
        {
            await Task.Delay(300);
            using var c = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var bad = new byte[20];
            bad[1] = 0x01; bad[3] = 40; bad[4] = 0x21; bad[5] = 0x12; bad[6] = 0xA4; bad[7] = 0x42;
            await c.SendAsync(bad, bad.Length, new IPEndPoint(IPAddress.Loopback, port));
            var r = c.ReceiveAsync();
            Assert.NotSame(r, await Task.WhenAny(r, Task.Delay(500)));
        }
        finally { cts.Cancel(); await s.StopAsync(CancellationToken.None); }
    }

    private static int FreeUdpPortPair()
    {
        for (var tries = 0; tries < 50; tries++)
        {
            using var a = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var p = ((IPEndPoint)a.Client.LocalEndPoint!).Port;
            if (p > 65000) continue;
            try { using var b = new UdpClient(new IPEndPoint(IPAddress.Loopback, p + 1)); return p; } catch (SocketException) { }
        }
        throw new InvalidOperationException("no free UDP port pair");
    }
}
