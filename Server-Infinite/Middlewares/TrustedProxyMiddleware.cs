using System.Net;
using ServerInfinite.Lobbies;
using NetworkAccess = ServerInfinite.Lobbies.NetworkAccess;
using Microsoft.Extensions.Options;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Middlewares;

/// <summary>
/// [2026-11-27 security] HTTPS in front of the matchmaker (Caddy on the same VPS). Requests that come from an address
/// in <see cref="SecurityConfigurations.TrustedProxies"/> take their source address from the last X-Forwarded-For
/// entry, so the source filter, rate limits, node binding and region still see the real player. Loopback is never
/// accepted as a proxy (the operator pages trust loopback), and a forwarded address that is loopback, private,
/// link-local or unspecified is refused, so nobody can reach LAN-only pages through the proxy. Requests from anyone
/// else keep their own address and their X-Forwarded-For is ignored (and removed).
/// </summary>
public sealed class TrustedProxyMiddleware
{
    private readonly RequestDelegate _next;
    private readonly HashSet<IPAddress> _proxies;

    public TrustedProxyMiddleware(RequestDelegate next, IOptions<CardServerConfig> options)
    {
        _next = next;
        _proxies = Parse(options.Value.Security.TrustedProxies);
    }

    public static HashSet<IPAddress> Parse(string? list)
    {
        var set = new HashSet<IPAddress>();
        foreach (var part in (list ?? "").Split(new[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            if (IPAddress.TryParse(part, out var ip) && NetworkAccess.Normalize(ip) is { } n && !IPAddress.IsLoopback(n)
                && !n.Equals(IPAddress.Any) && !n.Equals(IPAddress.IPv6Any))
                set.Add(n);
        return set;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var remote = NetworkAccess.Normalize(context.Connection.RemoteIpAddress);
        var fromProxy = remote is not null && _proxies.Contains(remote);
        if (fromProxy && context.Request.Headers.TryGetValue("X-Forwarded-For", out var xff))
        {
            var last = xff.ToString().Split(',').Select(s => s.Trim()).LastOrDefault(s => s.Length > 0);
            if (!IPAddress.TryParse(last ?? "", out var client) || NetworkAccess.Normalize(client) is not { } c
                || NetworkAccess.IsLan(c) || c.Equals(IPAddress.Any) || c.Equals(IPAddress.IPv6Any))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            context.Connection.RemoteIpAddress = c;
            if (string.Equals(context.Request.Headers["X-Forwarded-Proto"].ToString(), "https", StringComparison.OrdinalIgnoreCase))
                context.Request.Scheme = "https";
        }
        context.Request.Headers.Remove("X-Forwarded-For");
        context.Request.Headers.Remove("X-Forwarded-Proto");
        context.Request.Headers.Remove("X-Forwarded-Host");
        await _next(context);
    }
}

public static class TrustedProxyExtensions
{
    public static IApplicationBuilder UseTrustedProxy(this IApplicationBuilder builder) => builder.UseMiddleware<TrustedProxyMiddleware>();
}
