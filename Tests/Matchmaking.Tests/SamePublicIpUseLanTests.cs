using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// SamePublicIpUseLan (default off): in the CheckMatching room list sent to a cabinet, other humans behind the same
// public (STUN global) IP get their LAN ip:port in the global fields. 2026-11-25: the results-screen Team Up waiting
// practice dials the partner's global address, which two cabs behind one router without NAT loopback cannot reach.
// Normal match dialling (NetDiag.DialAddr: local when the global IPs match) must resolve to the same address.
public class SamePublicIpUseLanTests
{
    private const string Home = "198.51.100.7", Other = "203.0.113.9", Third = "192.0.2.44";
    private uint _node = 52000;

    private static Client Cl(uint node, string global, string local, uint port)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"H{node}", LocId = "JPN0JPN1", PrefCode = 13,
            GlobalIpaddress = global, GlobalPort = port, LocalIpaddress = local, LocalPort = port,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private static Client Cpu()
    {
        var c = new Client { NodeId = 0, PcbSerial = Matchmaker.NpcSerial, GlobalIpaddress = "0.0.0.0", LocalIpaddress = "0.0.0.0" };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "N" });
        return c;
    }

    private static Request.EntryMatching Entry(Client leader, Client member, uint apply = 1)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = leader, MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = leader.NodeId },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = 14 }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Groups.Add(new Request.EntryMatching.Group { Client = member, Player = new Player { BanapassportAmId = member.NodeId } });
        return e;
    }

    private static Matchmaker New(List<string> log, bool on) =>
        new(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3,
            NoCpuPartner = true, PairPracticeSearch = true, PairSearchLog = true, LoneTeamVsCpu = false,
            SamePublicIpUseLan = on, Log = log.Add,
        };

    private static (uint, Client)[] L(params (uint, Client)[] x) => x;

    [Fact]
    public void Default_is_off()
    {
        Assert.False(new Matchmaker(3, true, 15, 1).SamePublicIpUseLan);
        Assert.False(new ServerInfinite.Models.Config.OnlineMatchingConfigurations().SamePublicIpUseLan);
    }

    [Fact]
    public void Same_ip_partner_gets_its_lan_address_and_nothing_else_changes()
    {
        var me = Cl(1, Home, "192.168.1.69", 48001);
        var partner = Cl(2, Home, "192.168.1.73", 48002);
        var remote = Cl(3, Other, "10.0.0.5", 48003);
        var noLan = Cl(4, Home, "0.0.0.0", 0);
        var cpu = Cpu();
        var input = L((0, me), (0, partner), (1, remote), (1, noLan), (1, cpu));
        var r = NetDiag.SamePublicIpUseLan(me, input, out var n);
        Assert.Equal(1, n);
        Assert.Equal(5, r.Count);
        Assert.Same(me, r[0].Client);
        Assert.NotSame(partner, r[1].Client);
        Assert.Equal("192.168.1.73", r[1].Client.GlobalIpaddress);
        Assert.Equal(48002u, r[1].Client.GlobalPort);
        Assert.Equal("192.168.1.73", r[1].Client.LocalIpaddress);
        Assert.Equal(2u, r[1].Client.NodeId);
        Assert.Equal("H2", r[1].Client.PcbSerial);
        Assert.Equal(0u, r[1].Group);
        Assert.Same(remote, r[2].Client);
        Assert.Same(noLan, r[3].Client);
        Assert.Same(cpu, r[4].Client);
        Assert.Equal(Home, partner.GlobalIpaddress);   // the original object (shared by every cabinet's reply) is untouched
        Assert.Equal(48002u, partner.GlobalPort);
    }

    [Fact]
    public void Normal_match_dialling_resolves_to_the_same_address_for_every_pair()
    {
        var all = new[]
        {
            Cl(1, Home, "192.168.1.69", 48001), Cl(2, Home, "192.168.1.73", 48002),
            Cl(3, Other, "10.0.0.5", 48003), Cl(4, Third, "10.1.0.9", 48004), Cl(5, "::ffff:" + Home, "192.168.1.71", 48005),
        };
        var input = all.Select(c => (0u, c)).ToArray();
        foreach (var me in all)
        {
            var r = NetDiag.SamePublicIpUseLan(me, input, out _);
            for (var i = 0; i < all.Length; i++)
            {
                if (ReferenceEquals(all[i], me)) continue;
                Assert.Equal(NetDiag.DialAddr(me, all[i]).Addr, NetDiag.DialAddr(me, r[i].Client).Addr);
            }
        }
    }

    [Fact]
    public void Remote_cabinets_see_no_change_and_unknown_global_changes_nothing()
    {
        var a = Cl(1, Home, "192.168.1.69", 48001);
        var b = Cl(2, Home, "192.168.1.73", 48002);
        var c = Cl(3, Other, "10.0.0.5", 48003);
        var input = L((0, a), (0, b), (1, c));
        Assert.Same(input, NetDiag.SamePublicIpUseLan(c, input, out var n1));
        Assert.Equal(0, n1);
        Assert.Same(input, NetDiag.SamePublicIpUseLan(null, input, out var n2));
        Assert.Equal(0, n2);
        Assert.Same(input, NetDiag.SamePublicIpUseLan(Cl(9, "0.0.0.0", "192.168.1.5", 1), input, out var n3));
        Assert.Equal(0, n3);
        Assert.Same(input, NetDiag.SamePublicIpUseLan(Cl(9, "", "192.168.1.5", 1), input, out var n4));
        Assert.Equal(0, n4);
    }

    [Fact]
    public void Ipv4_mapped_global_counts_as_the_same_ip()
    {
        var me = Cl(1, Home, "192.168.1.69", 48001);
        var p = Cl(2, "::ffff:" + Home, "192.168.1.73", 48002);
        var r = NetDiag.SamePublicIpUseLan(me, L((0, me), (0, p)), out var n);
        Assert.Equal(1, n);
        Assert.Equal("192.168.1.73", r[1].Client.GlobalIpaddress);
    }

    private Matchmaker.Room FourHumanRoom(Matchmaker mm, out Client a, out Client b, out Client c, out Client d)
    {
        a = Cl(_node += 2, Home, "192.168.1.69", 48001); b = Cl(_node += 2, Home, "192.168.1.73", 48002);
        c = Cl(_node += 2, Other, "10.0.0.5", 48003); d = Cl(_node += 2, Third, "10.1.0.9", 48004);
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(a, b), 0));
        Assert.Null(mm.Check(a.NodeId, 1).Room);
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(c, d), 2));
        var room = mm.Check(a.NodeId, 3).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        return room;
    }

    [Fact]
    public void Off_room_lists_are_the_same_objects_for_every_cabinet()
    {
        var log = new List<string>();
        var mm = New(log, on: false);
        var room = FourHumanRoom(mm, out var a, out var b, out var c, out var d);
        foreach (var n in new[] { a.NodeId, b.NodeId, c.NodeId, d.NodeId })
        {
            var r = mm.ClientsFor(room, n);
            Assert.Equal(room.Clients.Count, r.Count);
            for (var i = 0; i < r.Count; i++)
            {
                Assert.Same(room.Clients[i].Client, r[i].Client);
                Assert.Equal(room.Clients[i].GroupId, r[i].Group);
            }
        }
        Assert.DoesNotContain(log, l => l.Contains("SAME-IP"));
    }

    [Fact]
    public void On_only_the_same_ip_partner_is_rewritten_and_only_for_its_partner()
    {
        var log = new List<string>();
        var mm = New(log, on: true);
        var room = FourHumanRoom(mm, out var a, out var b, out var c, out var d);
        Client Find(IReadOnlyList<(uint Group, Client Client)> l, Client x) => l.Single(e => e.Client.NodeId == x.NodeId).Client;

        var forA = mm.ClientsFor(room, a.NodeId);
        Assert.Equal("192.168.1.73", Find(forA, b).GlobalIpaddress);
        Assert.Equal(48002u, Find(forA, b).GlobalPort);
        Assert.Same(a, Find(forA, a));
        Assert.Same(c, Find(forA, c));
        Assert.Same(d, Find(forA, d));

        var forB = mm.ClientsFor(room, b.NodeId);
        Assert.Equal("192.168.1.69", Find(forB, a).GlobalIpaddress);
        Assert.Same(c, Find(forB, c));

        foreach (var remote in new[] { c, d })
        {
            var r = mm.ClientsFor(room, remote.NodeId);
            for (var i = 0; i < r.Count; i++) Assert.Same(room.Clients[i].Client, r[i].Client);
        }
        Assert.Equal(Home, a.GlobalIpaddress);
        Assert.Equal(Home, b.GlobalIpaddress);

        mm.ClientsFor(room, a.NodeId);   // polled again: still one log line per cabinet and room
        Assert.Single(log, l => l.Contains("SAME-IP") && l.Contains($"node={a.NodeId}:"));
        Assert.Single(log, l => l.Contains("SAME-IP") && l.Contains($"node={b.NodeId}:"));
        Assert.DoesNotContain(log, l => l.Contains("SAME-IP") && (l.Contains($"node={c.NodeId}:") || l.Contains($"node={d.NodeId}:")));
    }
}
