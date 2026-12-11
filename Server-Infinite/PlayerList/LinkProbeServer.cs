using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [exvs2-lobbies 2026-11-20] UDP side of <see cref="LinkProbeStore"/>: receives hello / pong, sends due pings.
/// Runs only when ConnectionFilter.Enabled and ConnectionFilter.Probe.Enabled.
/// </summary>
public sealed class LinkProbeServer : BackgroundService
{
    private readonly ConnectionFilterService _svc;
    private readonly ILogger<LinkProbeServer> _log;
    private readonly ConnectionFilterConfigurations _o;
    private UdpClient? _udp;

    public LinkProbeServer(ConnectionFilterService svc, IOptions<CardServerConfig> cfg, ILogger<LinkProbeServer> log)
    {
        _svc = svc;
        _o = cfg.Value.ConnectionFilter;
        _log = log;
    }

    /// <summary>The bound port (tests: Port 0 picks a free one).</summary>
    public int BoundPort { get; private set; }

    private static double Now() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!_svc.ProbesRunning) return;   // [2026-12-10 bars] also runs for bars alone while the connection filter is off
        try
        {
            _udp = new UdpClient(AddressFamily.InterNetworkV6);
            _udp.Client.DualMode = true;
            _udp.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, _o.Probe.Port));
            if (OperatingSystem.IsWindows()) try { _udp.Client.IOControl(-1744830452, new byte[] { 0 }, null); } catch { }   // SIO_UDP_CONNRESET off
        }
        catch (SocketException ex)
        {
            _log.LogWarning("Link probe: UDP port {Port} unavailable ({Error}); the connection filter treats reported wired as unverified.", _o.Probe.Port, ex.SocketErrorCode);
            return;
        }
        BoundPort = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        _log.LogInformation("Link probe listening on UDP {Port}", BoundPort);
        var send = SendLoopAsync(ct);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var r = await _udp.ReceiveAsync(ct);
                var from = r.RemoteEndPoint.Address.IsIPv4MappedToIPv6 ? new IPEndPoint(r.RemoteEndPoint.Address.MapToIPv4(), r.RemoteEndPoint.Port) : r.RemoteEndPoint;
                _svc.Probes.Receive(r.Buffer, from, Now());
            }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { }
            catch (ObjectDisposedException) { break; }
        }
        try { await send; } catch (OperationCanceledException) { }
        _udp.Dispose();
    }

    private async Task SendLoopAsync(CancellationToken ct)
    {
        var tick = TimeSpan.FromMilliseconds(Math.Clamp(_o.Probe.IntervalMs / 4, 10, 100));
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(tick, ct);
            foreach (var (to, packet) in _svc.Probes.DuePings(Now()))
            {
                try
                {
                    var dest = to.AddressFamily == AddressFamily.InterNetwork ? new IPEndPoint(to.Address.MapToIPv6(), to.Port) : to;
                    await _udp!.SendAsync(packet, dest, ct);
                }
                catch (SocketException) { }
            }
        }
    }
}
