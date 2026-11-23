using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Exvs2.Master.Registry;

/// <summary>Every few seconds: forget long-silent servers and (VerifyEndpoints) check that each endpoint's /status
/// answers as an EXVS2 matchmaker. With AllowPrivateEndpoints off the probe refuses to connect to private addresses
/// even when a public hostname resolves to one.</summary>
public sealed class MaintenanceService : BackgroundService
{
    private readonly ServerRegistry _registry;
    private readonly IOptionsMonitor<MasterOptions> _opt;
    private readonly IClock _clock;
    private readonly ILogger<MaintenanceService> _log;
    private readonly HttpClient _http;

    public MaintenanceService(ServerRegistry registry, IOptionsMonitor<MasterOptions> opt, IClock clock, ILogger<MaintenanceService> log)
    {
        _registry = registry;
        _opt = opt;
        _clock = clock;
        _log = log;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (ctx, ct) =>
            {
                var addrs = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct);
                if (!_opt.CurrentValue.AllowPrivateEndpoints) addrs = addrs.Where(a => !EndpointRules.IsPrivate(a)).ToArray();
                if (addrs.Length == 0) throw new HttpRequestException("endpoint resolves to no public address");
                var s = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try { await s.ConnectAsync(addrs, ctx.DnsEndPoint.Port, ct); return new NetworkStream(s, ownsSocket: true); }
                catch { s.Dispose(); throw; }
            },
        };
        _http = new HttpClient(handler);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("exvs2-master/1");
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await RunOnce(stop); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning("maintenance pass failed: {Error}", ex.Message); }
            try { await Task.Delay(TimeSpan.FromSeconds(5), stop); } catch (OperationCanceledException) { break; }
        }
    }

    internal async Task RunOnce(CancellationToken ct)
    {
        var removed = _registry.Sweep();
        if (removed > 0) _log.LogInformation("forgot {Count} silent server(s)", removed);
        var o = _opt.CurrentValue;
        if (!o.VerifyEndpoints) return;
        // [fed-release] servers relayed from peer masters: checked here too, so they stay listed while their own master is down
        if (o.RelayPeerLists)
            foreach (var e in _registry.RelayedDue())
            {
                var (rok, rerr) = await Probe(e.Endpoint, o, ct);
                _registry.MarkRelayedVerified(e.Id, e.Endpoint, rok, rerr);
            }
        var now = _clock.UtcNow;
        var due = _registry.All().Where(e => !_registry.IsStale(e)
            && (e.VerifyAttemptAt is null || (now - e.VerifyAttemptAt.Value).TotalSeconds >= (e.Verified ? Math.Max(30, o.VerifyEverySeconds) : 30))).Take(20).ToList();
        foreach (var e in due)
        {
            var (ok, err) = await Probe(e.Endpoint, o, ct);
            _registry.MarkVerified(e.Id, e.Endpoint, ok, err);
            if (!ok) _log.LogInformation("server {Id}: endpoint check failed ({Error})", e.Id, err);
        }
    }

    internal async Task<(bool, string?)> Probe(string endpoint, MasterOptions o, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Math.Clamp(o.VerifyTimeoutMs, 500, 15000));
        try
        {
            using var res = await _http.GetAsync(endpoint + "/status", HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!res.IsSuccessStatusCode) return (false, "status " + (int)res.StatusCode);
            await using var stream = await res.Content.ReadAsStreamAsync(cts.Token);
            var buf = new byte[8192];
            var n = 0;
            int r;
            while (n < buf.Length && (r = await stream.ReadAsync(buf.AsMemory(n), cts.Token)) > 0) n += r;
            using var doc = JsonDocument.Parse(buf.AsMemory(0, n));
            return doc.RootElement.TryGetProperty("service", out var s) && s.GetString() == "exvs2-matchmaking"
                ? (true, null) : (false, "not an EXVS2 matchmaker");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (false, "timeout"); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or SocketException) { return (false, "unreachable"); }
    }

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }
}
