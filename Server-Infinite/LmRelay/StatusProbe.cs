using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.LmRelay;

/// <summary>
/// [exvs2-lobbies 2026-11-19] Server browser "Add server" check: GET http(s)://host:port/status once, safely.
/// http/https only; the path is always /status; redirects aren't followed; 3 s timeout; at most 64 KiB read; no proxy.
/// For players, the host's addresses are resolved first and the request is refused if any of them is private,
/// loopback, link-local, CGNAT, multicast, reserved or a cloud metadata address, and the connection then goes only to
/// the addresses that were checked (no second DNS lookup to slip through). Ports below 1024 other than 80 / 443 are
/// refused for players too. The operator may check LAN addresses.
/// </summary>
public sealed class StatusProbe
{
    public const int MaxBytes = 64 * 1024;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    public enum Outcome { Ok, Invalid, Blocked, Offline, Unknown }

    public sealed record Result(Outcome Outcome, string? Message, ServerBrowserItem? Item, string? Body = null);

    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    private readonly Func<IReadOnlyList<IPAddress>, int, HttpMessageHandler> _handlerFor;

    public StatusProbe(Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null,
        Func<IReadOnlyList<IPAddress>, int, HttpMessageHandler>? handlerFor = null)
    {
        _resolve = resolve ?? ((h, ct) => Dns.GetHostAddressesAsync(h, ct));
        _handlerFor = handlerFor ?? PinnedHandler;
    }

    public static bool IsBlocked(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (a.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = a.GetAddressBytes();
            return b[0] == 0 || b[0] == 10 || b[0] == 127
                || (b[0] == 100 && (b[1] & 0xC0) == 64)              // 100.64.0.0/10 CGNAT (also 100.100.100.200 metadata)
                || (b[0] == 169 && b[1] == 254)                       // link-local, 169.254.169.254 metadata
                || (b[0] == 172 && (b[1] & 0xF0) == 16)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 192 && b[1] == 0 && b[2] == 0)            // 192.0.0.0/24 (incl. 192.0.0.192 metadata)
                || (b[0] == 192 && b[1] == 0 && b[2] == 2)
                || (b[0] == 198 && (b[1] & 0xFE) == 18)               // 198.18.0.0/15 benchmarking
                || (b[0] == 198 && b[1] == 51 && b[2] == 100)
                || (b[0] == 203 && b[1] == 0 && b[2] == 113)
                || b[0] >= 224;                                       // multicast, reserved, broadcast
        }
        if (a.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (a.Equals(IPAddress.IPv6Loopback) || a.Equals(IPAddress.IPv6Any)) return true;
            var b = a.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true;                   // fc00::/7 unique local (incl. fd00:ec2::254)
            if (b[0] == 0xFE && (b[1] & 0xC0) is 0x80 or 0xC0) return true; // fe80::/10 link-local, fec0::/10 site-local
            if (b[0] == 0xFF) return true;                            // multicast
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8) return true; // 2001:db8::/32
            if (b[0] == 0x20 && b[1] == 0x02) return IsBlocked(new IPAddress(b[2..6]));   // 6to4 → embedded IPv4
            if (b[0] == 0 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B) return IsBlocked(new IPAddress(b[12..16])); // NAT64
            if (b.Take(12).All(x => x == 0)) return true;             // ::/96 (IPv4-compatible, unspecified)
            return false;
        }
        return true;
    }

    public Task<Result> ProbeAsync(string? name, string? rawUrl, bool allowPrivate, CancellationToken ct) =>
        ProbeAsync(name, rawUrl, allowPrivate, "/status", ct);

    public async Task<Result> ProbeAsync(string? name, string? rawUrl, bool allowPrivate, string path, CancellationToken ct)
    {
        var uri = ServerBrowserService.EndpointUri(rawUrl, path);
        if (uri is null) return new(Outcome.Invalid, "Enter the matchmaker's address, for example la.example.org:28090 or http://host:28090/match.", null);
        if (!allowPrivate && uri.Port < 1024 && uri.Port is not (80 or 443))
            return new(Outcome.Blocked, "That port isn't allowed. Matchmakers use ports like 28090.", null);
        IPAddress[] addrs;
        var host = uri.Host.Trim('[', ']');
        if (IPAddress.TryParse(host, out var literal)) addrs = new[] { literal };
        else
        {
            try
            {
                using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                dnsCts.CancelAfter(Timeout);
                addrs = await _resolve(host, dnsCts.Token);
            }
            catch (Exception) { return new(Outcome.Offline, "That host name wasn't found.", Row(name, "Offline")); }
        }
        if (addrs.Length == 0) return new(Outcome.Offline, "That host name wasn't found.", Row(name, "Offline"));
        if (!allowPrivate && addrs.Any(IsBlocked))
            return new(Outcome.Blocked, "That address is on a private or local network, so this server won't check it for you.", null);

        var item = Row(name, "Offline");
        try
        {
            using var handler = _handlerFor(addrs, uri.Port);
            using var http = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout };
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.Accept.ParseAdd("application/json");
            var sw = Stopwatch.StartNew();
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            sw.Stop();
            item.PingMs = (int)Math.Min(int.MaxValue, sw.ElapsedMilliseconds);
            item.SignalBars = ServerBrowserService.Bars(item.PingMs);
            item.Reachability = "Online";
            if ((int)res.StatusCode is >= 300 and < 400) { item.Reachability = "Unknown"; return new(Outcome.Unknown, "It answered with a redirect, which isn't followed.", item); }
            if ((int)res.StatusCode == 429) { item.RateLimited = true; item.Reachability = "Unknown"; return new(Outcome.Unknown, "It's busy (rate limited). Try again later.", item); }
            if (!res.IsSuccessStatusCode) { item.Reachability = "Unknown"; return new(Outcome.Unknown, "It answered, but /status isn't there.", item); }
            var body = await ReadCapped(res, ct);
            if (body is null) { item.Reachability = "Unknown"; return new(Outcome.Unknown, "The reply is too large to be a matchmaker's /status.", item); }
            if (path == "/players")
            {
                if (ServerBrowserService.ApplyPlayers(body) is null)
                { item.Reachability = "Unknown"; return new(Outcome.Unknown, "It answered, but not like a matchmaker player list.", item, body); }
                ServerBrowserService.ApplyStatus(item, body);
                return new(Outcome.Ok, null, item, body);
            }
            if (ServerBrowserService.ApplyStatus(item, body) is null) { item.Reachability = "Unknown"; return new(Outcome.Unknown, "It answered, but not like a matchmaker.", item, body); }
            return new(Outcome.Ok, null, item, body);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException or SocketException && !ct.IsCancellationRequested)
        {
            return new(Outcome.Offline, "It didn't answer.", item);
        }
    }

    private static async Task<string?> ReadCapped(HttpResponseMessage res, CancellationToken ct)
    {
        if (res.Content.Headers.ContentLength is long len && len > MaxBytes) return null;
        await using var s = await res.Content.ReadAsStreamAsync(ct);
        var buf = new byte[MaxBytes + 1];
        var total = 0;
        int n;
        while (total < buf.Length && (n = await s.ReadAsync(buf.AsMemory(total, buf.Length - total), ct)) > 0) total += n;
        if (total > MaxBytes) return null;
        return System.Text.Encoding.UTF8.GetString(buf, 0, total);
    }

    private static ServerBrowserItem Row(string? name, string reach)
    {
        var n = (name ?? "").Trim();
        if (n.Length > 60) n = n[..60];
        var region = ServerBrowserService.Region(n);
        return new ServerBrowserItem { Name = n, RegionCode = region.code, RegionLabel = region.label, Reachability = reach };
    }

    /// <summary>Connects only to the addresses that were checked; no redirects, no proxy, no cookies.</summary>
    private static HttpMessageHandler PinnedHandler(IReadOnlyList<IPAddress> addrs, int port) => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectTimeout = Timeout,
        MaxResponseHeadersLength = 16,
        PooledConnectionLifetime = TimeSpan.FromSeconds(5),
        ConnectCallback = async (ctx, ct) =>
        {
            Exception? last = null;
            foreach (var a in addrs)
            {
                var sock = new Socket(a.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await sock.ConnectAsync(new IPEndPoint(a, port), ct);
                    return new NetworkStream(sock, ownsSocket: true);
                }
                catch (Exception e) { last = e; sock.Dispose(); }
            }
            throw last ?? new SocketException((int)SocketError.HostUnreachable);
        },
    };
}

/// <summary>[exvs2-lobbies 2026-11-19] At most N actions per minute per key (a sliding window).</summary>
public sealed class PerMinuteLimiter
{
    private readonly ConcurrentDictionary<string, Queue<DateTime>> _hits = new();
    private readonly Func<DateTime> _now;

    public PerMinuteLimiter(Func<DateTime>? now = null) => _now = now ?? (() => DateTime.UtcNow);

    public bool TryTake(string key, int perMinute)
    {
        if (perMinute <= 0) return false;
        var q = _hits.GetOrAdd(key, _ => new Queue<DateTime>());
        lock (q)
        {
            var now = _now();
            while (q.Count > 0 && now - q.Peek() >= TimeSpan.FromMinutes(1)) q.Dequeue();
            if (q.Count >= perMinute) return false;
            q.Enqueue(now);
        }
        if (_hits.Count > 10000)
            foreach (var (k, v) in _hits)
                lock (v) if (v.Count == 0 || _now() - v.Peek() >= TimeSpan.FromMinutes(1)) _hits.TryRemove(k, out _);
        return true;
    }
}
