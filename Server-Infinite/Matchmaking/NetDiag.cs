using nue.protocol.mms;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [exvs2-lobbies / EXPERIMENTAL] Address / NAT diagnostics for the log (analysis/networking-issues.md §6).
/// Only node ids, IPs, ports and NAT types are printed: never pcb_serial values or card data.
/// </summary>
public static class NetDiag
{
    public static string Norm(string? ip)
    {
        var s = (ip ?? "").Trim();
        return s.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase) ? s[7..] : s;   // IPv4-mapped source
    }

    /// <summary>Default network realms (analysis/lm-and-online.md): cabinets whose STUN global IP is in different
    /// realms can't reach each other and are never put in one room. Anything not listed = "internet".</summary>
    public static readonly IReadOnlyList<(string Name, string Cidr)> DefaultRealms = new[]
    {
        ("radmin", "26.0.0.0/8"), ("hamachi", "25.0.0.0/8"), ("cgnat-overlay", "100.64.0.0/10"),
        ("lan", "10.0.0.0/8"), ("lan", "172.16.0.0/12"), ("lan", "192.168.0.0/16"), ("lan", "127.0.0.0/8"),
    };

    /// <summary>"name=cidr,name=cidr" -> realms; "" = defaults; "off" / "none" = realm matching disabled (null).</summary>
    public static IReadOnlyList<(string Name, string Cidr)>? ParseRealms(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return DefaultRealms;
        if (spec.Trim().ToLowerInvariant() is "off" or "none") return null;
        return spec.Split(',').Select(x => x.Split('=', 2)).Where(x => x.Length == 2)
            .Select(x => (x[0].Trim(), x[1].Trim())).ToList();
    }

    /// <summary>"unknown" (no STUN address), the first realm containing the IP, or "internet".</summary>
    public static string Realm(string? ip, IReadOnlyList<(string Name, string Cidr)>? realms = null)
    {
        var s = Norm(ip);
        if (s is "" or "0.0.0.0" || !System.Net.IPAddress.TryParse(s, out var a)) return "unknown";
        foreach (var (name, cidr) in realms ?? DefaultRealms)
            if (System.Net.IPNetwork.TryParse(cidr, out var net) && net.Contains(a)) return name;
        return "internet";
    }

    /// <summary>pcb_serial alone is not unique across stores / homes (the POC hook defaults every install to serial
    /// 0001). Same cabinet = same serial and same STUN global IP; serial only when either has no global IP.</summary>
    public static bool SameCabinet(Client a, Client b)
    {
        if (string.IsNullOrEmpty(a.PcbSerial) || a.PcbSerial != b.PcbSerial) return false;
        string ga = Norm(a.GlobalIpaddress), gb = Norm(b.GlobalIpaddress);
        return ga is "" or "0.0.0.0" || gb is "" or "0.0.0.0" || ga == gb;
    }

    /// <summary>"SHOPA=203.0.113.10/32 203.0.113.11/32,SHOPB=198.51.100.0/28" -> (name, network) list.</summary>
    public static List<(string Name, System.Net.IPNetwork Net)> ParseShopKeys(string? spec)
    {
        var list = new List<(string, System.Net.IPNetwork)>();
        foreach (var part in (spec ?? "").Split(','))
        {
            var kv = part.Split('=', 2);
            if (kv.Length != 2) continue;
            foreach (var c in kv[1].Split(' ', StringSplitOptions.RemoveEmptyEntries))
                if (System.Net.IPNetwork.TryParse(c.Trim(), out var net)) list.Add((kv[0].Trim(), net));
        }
        return list;
    }

    /// <summary>[in-store federation] Only a shop known by its public IP or by a configured shop key is the same shop on
    /// every server. A realm (LAN / overlay STUN), an HTTP source or "unknown" is local to one server's view.</summary>
    public static bool ShopSiteFederable(string site) => site.StartsWith("ip:", StringComparison.Ordinal) || site.StartsWith("shop:", StringComparison.Ordinal);

    /// <summary>[in-store federation] The shop's tag sent to peers: a hash of the site (no IP or shop name in the ticket field).</summary>
    public static string ShopTag(string site) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("exvs2-shop-v1|" + site)))[..32].ToLowerInvariant();

    public static bool IsShopTag(string? tag) => tag is { Length: 32 } && tag.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>Which shop a cabinet is in, for in-store match. The shop code it sends (from loc_id) is the same on
    /// every POC install (place_id JPN1), but a store's cabinets share one public IP. Order: configured shop key >
    /// STUN public IP (internet realm) > realm name (LAN / overlay STUN = one virtual store) > HTTP source > unknown.</summary>
    public static string ShopSite(Client c, string? source, IReadOnlyList<(string Name, string Cidr)>? realms,
        IReadOnlyList<(string Name, System.Net.IPNetwork Net)> shopKeys)
    {
        string g = Norm(c.GlobalIpaddress), src = Norm(source);
        foreach (var ip in new[] { g, src })
            if (System.Net.IPAddress.TryParse(ip, out var a))
                foreach (var (name, net) in shopKeys)
                    if (net.Contains(a)) return "shop:" + name;
        var r = realms != null ? Realm(g, realms) : g is "" or "0.0.0.0" ? "unknown" : "internet";
        if (r == "internet") return "ip:" + g;
        if (r != "unknown") return "realm:" + r;
        return src != "" ? "src:" + src : "unknown";
    }

    private static bool IsLoopback(string ip) => ip.StartsWith("127.") || ip is "::1" or "localhost";

    /// <summary>Class: "no-nat" (STUN global == adapter local), "nat", "stun-missing". Mismatch: STUN global IP
    /// differs from the IP the HTTP request came from (loopback sources are ignored).</summary>
    public static (string Class, bool Mismatch) Classify(Client c, string? source)
    {
        string g = Norm(c.GlobalIpaddress), l = Norm(c.LocalIpaddress), src = Norm(source);
        var cls = g is "" or "0.0.0.0" ? "stun-missing" : g == l ? "no-nat" : "nat";
        return (cls, src != "" && cls != "stun-missing" && g != src && !IsLoopback(src));
    }

    public static string Describe(Client c, string? source, IReadOnlyList<(string Name, string Cidr)>? realms = null)
    {
        var (cls, mismatch) = Classify(c, source);
        return $"node={c.NodeId} src={(Norm(source) is var s && s != "" ? s : "-")} " +
               $"local={Or(c.LocalIpaddress)}:{c.LocalPort} global={Or(c.GlobalIpaddress)}:{c.GlobalPort} " +
               $"nat={(int)c.NatMappingType}/{(int)c.NatFilteringType} class={cls} realm={Realm(c.GlobalIpaddress, realms)}" +
               $"{(mismatch ? " MISMATCH" : "")}";
    }

    /// <summary>What <paramref name="me"/> dials for <paramref name="peer"/> (exe 0x140794590): the peer's local
    /// ip:port when both STUN global IPs are equal, else its global ip:port.</summary>
    public static (string How, string Addr) DialAddr(Client me, Client peer)
    {
        var g = Norm(me.GlobalIpaddress);
        return g != "" && g == Norm(peer.GlobalIpaddress)
            ? ("local", $"{Or(peer.LocalIpaddress)}:{peer.LocalPort}")
            : ("global", $"{Or(peer.GlobalIpaddress)}:{peer.GlobalPort}");
    }

    /// <summary>
    /// [SamePublicIpUseLan] The client list one cabinet (<paramref name="me"/>) receives. Every OTHER human whose STUN
    /// global IP equals <paramref name="me"/>'s gets a copy with its LAN ip:port in the global fields. Everyone else
    /// (the cabinet itself, members behind other public IPs, CPU stand-ins, members without a usable LAN address) is
    /// passed through as the same object. The originals are never modified.
    /// For normal match dialling (<see cref="DialAddr"/>) nothing changes: before, equal global IPs picked the local
    /// address; after, the global IPs differ and the (rewritten) global address is that same LAN ip:port. Paths that
    /// always use the global address (the results-screen Team Up waiting practice, 2026-11-25) reach the LAN address
    /// instead of the shared public one, which needs NAT loopback on the router.
    /// </summary>
    public static IReadOnlyList<(uint Group, Client Client)> SamePublicIpUseLan(Client? me,
        IReadOnlyList<(uint Group, Client Client)> clients, out int rewritten)
    {
        rewritten = 0;
        var g = me == null ? "" : Norm(me.GlobalIpaddress);
        if (g == "" || g == "0.0.0.0") return clients;
        var list = new List<(uint Group, Client Client)>(clients.Count);
        foreach (var (grp, c) in clients)
        {
            var l = Norm(c.LocalIpaddress);
            if (ReferenceEquals(c, me) || (c.NodeId == me!.NodeId && c.PcbSerial == me.PcbSerial) ||
                !Matchmaker.Unit.IsHuman(c) || Norm(c.GlobalIpaddress) != g ||
                l == "" || l == "0.0.0.0" || l == g || c.LocalPort == 0)
            {
                list.Add((grp, c));
                continue;
            }
            var copy = ProtoBuf.Serializer.DeepClone(c);
            copy.GlobalIpaddress = c.LocalIpaddress;
            copy.GlobalPort = c.LocalPort;
            list.Add((grp, copy));
            rewritten++;
        }
        return rewritten == 0 ? clients : list;
    }

    /// <summary>One line per room: every human's addresses and, for each human pair, which path is used.</summary>
    public static string MatchLine(uint roomId, IEnumerable<(uint Group, Client Client)> clients,
        IReadOnlyDictionary<uint, string> sourceByNode, IReadOnlyList<(string Name, string Cidr)>? realms = null)
    {
        var hs = clients.Where(x => Matchmaker.Unit.IsHuman(x.Client)).ToList();
        var parts = hs.Select(x => $"g{x.Group} {Describe(x.Client, sourceByNode.GetValueOrDefault(x.Client.NodeId), realms)}");
        var pairs = new List<string>();
        for (var i = 0; i < hs.Count; i++)
            for (var j = i + 1; j < hs.Count; j++)
            {
                Client a = hs[i].Client, b = hs[j].Client;
                var (how, ab) = DialAddr(a, b);
                var (_, ba) = DialAddr(b, a);
                pairs.Add($"{a.NodeId}<->{b.NodeId} {how}{(how == "local" ? " same-NAT" : "")} ({ab} / {ba})");
            }
        return $"MATCH-NET room={roomId} | {string.Join(" ; ", parts)} | pairs: {(pairs.Count > 0 ? string.Join(" ; ", pairs) : "-")}";
    }

    private static string Or(string? s) => string.IsNullOrEmpty(s) ? "-" : s;
}
