using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ServerInfinite.PlayerList;

/// <summary>
/// [exvs2-lobbies 2026-11-18] wired / wifi / unknown from the adapter that would carry a route to a remote host.
/// Never returns adapter names, SSIDs, IPs or MACs.
/// </summary>
public static class ConnectionType
{
    public static string DetectTo(string? host, int port = 28090)
    {
        if (string.IsNullOrWhiteSpace(host)) return DetectDefault();
        try
        {
            var h = host.Trim().Trim('[', ']');
            if (!IPAddress.TryParse(h, out var ip))
            {
                var addrs = Dns.GetHostAddresses(h);
                ip = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                     ?? addrs.FirstOrDefault();
                if (ip is null) return DetectDefault();
            }
            return DetectTo(ip, port);
        }
        catch (Exception)
        {
            return DetectDefault();
        }
    }

    public static string DetectTo(IPAddress remote, int port = 28090)
    {
        try
        {
            using var s = new Socket(remote.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            s.Connect(new IPEndPoint(remote, port <= 0 ? 9 : port));
            if (s.LocalEndPoint is not IPEndPoint local) return DetectDefault();
            return OfAddress(local.Address);
        }
        catch (Exception)
        {
            return DetectDefault();
        }
    }

    public static string DetectDefault()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                var props = nic.GetIPProperties();
                if (props.GatewayAddresses.All(g => g.Address is null || g.Address.Equals(IPAddress.Any)
                                                    || g.Address.Equals(IPAddress.IPv6Any)))
                    continue;
                var kind = KindOf(nic);
                if (kind != "unknown") return kind;
            }
        }
        catch (Exception) { }
        return "unknown";
    }

    public static string OfAddress(IPAddress local)
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.GetIPProperties().UnicastAddresses.Any(u => u.Address.Equals(local)))
                    return KindOf(nic);
            }
        }
        catch (Exception) { }
        return "unknown";
    }

    public static string KindOf(NetworkInterface nic)
    {
        if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
            or NetworkInterfaceType.Ppp)
            return "unknown";
        if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) return "wifi";
        if (nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet
            or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT
            or NetworkInterfaceType.Ethernet3Megabit)
            return HasWirelessSysfs(nic.Name) ? "wifi" : "wired";
        if (HasWirelessSysfs(nic.Name)) return "wifi";
        return "unknown";
    }

    public static bool HasWirelessSysfs(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (name.IndexOfAny(new[] { '/', '\\', '\0' }) >= 0) return false;
        try { return Directory.Exists(Path.Combine("/sys/class/net", name, "wireless")); }
        catch (Exception) { return false; }
    }
}
