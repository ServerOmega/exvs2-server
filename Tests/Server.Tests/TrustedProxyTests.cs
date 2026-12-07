using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using ServerInfinite.Middlewares;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-11-27 security] HTTPS reverse proxy in front of the matchmaker: real source address from X-Forwarded-For, only from the configured proxy.</summary>
public sealed class TrustedProxyTests
{
    private const string Proxy = "198.51.100.10";

    private static async Task<(int Status, IPAddress? Seen, string Scheme, bool Next)> Run(string remote, string? xff, string proxies = Proxy, string? proto = null)
    {
        var cfg = new CardServerConfig(); cfg.Security.TrustedProxies = proxies;
        IPAddress? seen = null; var scheme = ""; var next = false;
        var mw = new TrustedProxyMiddleware(ctx => { seen = ctx.Connection.RemoteIpAddress; scheme = ctx.Request.Scheme; next = true;
            Assert.False(ctx.Request.Headers.ContainsKey("X-Forwarded-For")); return Task.CompletedTask; }, Options.Create(cfg));
        var c = new DefaultHttpContext();
        c.Request.Scheme = "http";
        c.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        if (xff != null) c.Request.Headers["X-Forwarded-For"] = xff;
        if (proto != null) c.Request.Headers["X-Forwarded-Proto"] = proto;
        await mw.InvokeAsync(c);
        return (c.Response.StatusCode, seen, scheme, next);
    }

    [Fact]
    public async Task Proxy_request_takes_the_forwarded_address_and_scheme()
    {
        var r = await Run(Proxy, "198.51.100.7", proto: "https");
        Assert.True(r.Next); Assert.Equal(IPAddress.Parse("198.51.100.7"), r.Seen); Assert.Equal("https", r.Scheme);
    }

    [Fact]
    public async Task Only_the_last_entry_counts()
    {
        var r = await Run(Proxy, "127.0.0.1, 198.51.100.7");
        Assert.Equal(IPAddress.Parse("198.51.100.7"), r.Seen);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("10.0.0.5")]
    [InlineData("192.168.1.72")]
    [InlineData("0.0.0.0")]
    [InlineData("not-an-ip")]
    [InlineData("")]
    public async Task Proxy_request_forwarding_a_lan_or_bad_address_is_refused(string xff)
    {
        var r = await Run(Proxy, xff);
        Assert.False(r.Next); Assert.Equal(400, r.Status);
    }

    [Fact]
    public async Task Anyone_else_keeps_their_own_address()
    {
        var r = await Run("203.0.113.9", "127.0.0.1", proto: "https");
        Assert.True(r.Next); Assert.Equal(IPAddress.Parse("203.0.113.9"), r.Seen); Assert.Equal("http", r.Scheme);
    }

    [Fact]
    public async Task Loopback_is_never_a_trusted_proxy()
    {
        var r = await Run("127.0.0.1", "198.51.100.7", proxies: "127.0.0.1 ::1");
        Assert.True(r.Next); Assert.Equal(IPAddress.Loopback, r.Seen);
        Assert.Empty(TrustedProxyMiddleware.Parse("127.0.0.1, ::1, 0.0.0.0, junk"));
    }

    [Fact]
    public async Task Empty_list_trusts_nobody()
    {
        var r = await Run(Proxy, "198.51.100.7", proxies: "");
        Assert.Equal(IPAddress.Parse(Proxy), r.Seen);
    }

    [Fact]
    public async Task Proxy_request_without_a_header_keeps_the_proxy_address()
    {
        var r = await Run(Proxy, null);
        Assert.True(r.Next); Assert.Equal(IPAddress.Parse(Proxy), r.Seen);
    }
}
