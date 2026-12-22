using nue.protocol.mms;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>
/// [2026-11-25 in-store federation] One shop's cabinets (one local LM, one public IP) whose Clients point at different
/// matchmakers. 2026-11-25 22:21 PT: four cabs on LA / LA / Taipei / Paris never met (each server only saw its own);
/// all on LA they matched at once. With Federation.SharedInStore on every server, in-store searches go to peers with
/// the shop's tag and the lower-id server hosts one room. Different shops never meet; a peer that did not opt in
/// never gets in-store searches.
/// </summary>
public sealed class InStoreFederationTests
{
    private const uint InStoreSolo = 15, InStoreTeam = 16;
    private uint _node = 7000;
    private uint _am;

    private static (FedWorld W, FedServer La, FedServer Fr, FedServer Tw) Three(bool la = true, bool fr = true, bool tw = true,
        Action<Matchmaker>? mm = null)
    {
        var w = new FedWorld();
        var a = w.Add("la", 101, tweak: c => c.SharedInStore = la, mmTweak: mm);
        var b = w.Add("fr", 202, tweak: c => c.SharedInStore = fr, mmTweak: mm);
        var c = w.Add("tw", 303, tweak: c => c.SharedInStore = tw, mmTweak: mm);
        w.Start();
        return (w, a, b, c);
    }

    /// <summary>An in-store EntryMatching from a cab behind <paramref name="shopIp"/> (its STUN global IP).</summary>
    private (uint Node, uint Am) Cab(FedWorld w, FedServer s, string shopIp, uint world = InStoreSolo, string? lan = null,
        bool team = false, double waited = 1)
    {
        Client C(uint node)
        {
            var c = new Client
            {
                NodeId = node, PcbSerial = $"P{node}", LocId = "JPN1", PrefCode = 13,
                LocalIpaddress = lan ?? $"10.245.0.{node % 200}", LocalPort = 50000, GlobalIpaddress = shopIp, GlobalPort = 40000 + node % 1000,
                NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent,
            };
            c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
            return c;
        }
        // cards from the Client's own card server (not any peer's block), like the live cabs
        var am = (uint)(2078 * 1_000_000 + ++_am);
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = C(++_node), MatchingTimeout = 150, Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world },
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0x100000 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        if (team)
            e.Groups.Add(new Request.EntryMatching.Group { Client = C(++_node), Player = new Player { BanapassportAmId = (uint)(2078 * 1_000_000 + ++_am) } });
        Assert.Equal(ErrorCode.Success, s.Mm.Entry(e, w.Now() - waited, shopIp));
        return (e.Myclient.NodeId, am);
    }

    private static string Lowest(params FedServer[] s) => s.Select(x => x.Key.ServerId).OrderBy(x => x, StringComparer.Ordinal).First();

    [Fact]
    public async Task OneShop_FourCabsOnThreeServers_OneRoom_HostedByTheLowestId()
    {
        var (w, la, fr, tw) = Three();
        await w.Pump(1);   // descriptors
        const string shop = "198.51.100.45";
        var cabs = new[] { (la, Cab(w, la, shop)), (la, Cab(w, la, shop)), (tw, Cab(w, tw, shop)), (fr, Cab(w, fr, shop)) };
        await w.Pump(5);
        var rooms = cabs.Select(x => w.Room(x.Item1, x.Item2.Node)).ToList();
        Assert.All(rooms, Assert.NotNull);
        Assert.Single(rooms.Select(r => r!.RoomId).Distinct());
        var room = rooms[0]!;
        Assert.True(Matchmaker.IsFedRoomId(room.RoomId));
        Assert.Equal(4, room.Humans);
        Assert.Equal(2, room.Clients.Count(c => c.GroupId == 0));
        Assert.Equal(2, room.Clients.Count(c => c.GroupId == 1));
        Assert.Equal(cabs.Select(c => c.Item2.Node).OrderBy(x => x), room.Clients.Select(c => c.Client.NodeId).OrderBy(x => x));
        var host = new[] { la, fr, tw }.Single(s => s.Key.ServerId == Lowest(la, fr, tw));
        Assert.Equal(1, host.Mm.FedCounters().Committed);
        Assert.Equal(1, host.Mm.FedInStoreRooms);
        Assert.Contains(host.Log, l => l.StartsWith("INSTORE-FED") && !l.Contains(shop));
        Assert.Equal(1, new[] { la, fr, tw }.Sum(s => s.Mm.FedCounters().Committed));   // one room, one host
        // the signed match record names each card under its own home server (results go to each card's home)
        var rec = Assert.Single(host.Node.Records).ToJsonString();
        foreach (var (s, c) in cabs) Assert.Contains($"{s.Key.ServerId}/{c.Am}", rec);
    }

    [Fact]
    public async Task SameShop_CabinetsThatChoseEachOther_StillMeetAcrossRegions()
    {
        // Same-shop in-store matching skips the connection filter, including "Same region only".
        var (w, la, fr, tw) = Three(mm: m => { m.ConnFilterEnabled = true; m.ConnFilterWidenSteps = new double[] { 60, 120 }; });
        await w.Pump(1);
        const string shop = "198.51.100.45";
        PlayerConn Side(string region) => new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, Region = region, SameRegion = true };
        var cabs = new[] { (la, Cab(w, la, shop)), (la, Cab(w, la, shop)), (tw, Cab(w, tw, shop)), (fr, Cab(w, fr, shop)) };
        la.Conns[cabs[0].Item2.Am] = Side("NA");
        la.Conns[cabs[1].Item2.Am] = Side("NA");
        tw.Conns[cabs[2].Item2.Am] = Side("EU");
        fr.Conns[cabs[3].Item2.Am] = Side("EU");
        await w.Pump(5);
        var rooms = cabs.Select(x => w.Room(x.Item1, x.Item2.Node)).ToList();
        Assert.All(rooms, Assert.NotNull);
        Assert.Single(rooms.Select(r => r!.RoomId).Distinct());
    }

    [Fact]
    public async Task SameIpMembers_GetTheirLanAddress_InTheCrossRoom()
    {
        var (w, la, fr, tw) = Three(mm: m => m.SamePublicIpUseLan = true);
        await w.Pump(1);
        const string shop = "198.51.100.45";
        var a = Cab(w, la, shop, lan: "10.245.0.69");
        Cab(w, la, shop, lan: "10.245.0.73");
        Cab(w, tw, shop, lan: "10.245.0.71");
        var d = Cab(w, fr, shop, lan: "10.245.0.72");
        await w.Pump(5);
        var room = w.Room(fr, d.Node)!;
        Assert.NotNull(room);
        var list = fr.Mm.ClientsFor(room, d.Node);
        var cabA = list.Single(x => x.Client.NodeId == a.Node).Client;
        Assert.Equal("10.245.0.69", cabA.GlobalIpaddress);   // Paris's cab dials LA's cab on the shop LAN
    }

    [Fact]
    public async Task TwoShops_SplitTheSameWay_NeverMix()
    {
        var (w, la, fr, tw) = Three();
        await w.Pump(1);
        const string s1 = "198.51.100.45", s2 = "192.0.2.77";
        var one = new[] { (la, Cab(w, la, s1)), (la, Cab(w, la, s1)), (fr, Cab(w, fr, s1)), (tw, Cab(w, tw, s1)) };
        var two = new[] { (la, Cab(w, la, s2)), (fr, Cab(w, fr, s2)), (fr, Cab(w, fr, s2)), (tw, Cab(w, tw, s2)) };
        await w.Pump(6);
        var r1 = one.Select(x => w.Room(x.Item1, x.Item2.Node)!).ToList();
        var r2 = two.Select(x => w.Room(x.Item1, x.Item2.Node)!).ToList();
        Assert.All(r1.Concat(r2), Assert.NotNull);
        Assert.Single(r1.Select(r => r.RoomId).Distinct());
        Assert.Single(r2.Select(r => r.RoomId).Distinct());
        Assert.NotEqual(r1[0].RoomId, r2[0].RoomId);
        Assert.All(r1[0].Clients, c => Assert.Equal(s1, c.Client.GlobalIpaddress));
        Assert.All(r2[0].Clients, c => Assert.Equal(s2, c.Client.GlobalIpaddress));
    }

    [Fact]
    public async Task TwoCabsOfOneShop_PlusTwoOfAnother_NoRoom()
    {
        var (w, la, fr, tw) = Three();
        await w.Pump(1);
        var x = new[] { (la, Cab(w, la, "198.51.100.45")), (fr, Cab(w, fr, "198.51.100.45")),
                        (tw, Cab(w, tw, "192.0.2.77")), (la, Cab(w, la, "192.0.2.77")) };
        await w.Pump(5);
        Assert.All(x, c => Assert.Null(w.Room(c.Item1, c.Item2.Node)));
    }

    [Fact]
    public async Task AllCabsOnOneServer_StillALocalRoom()
    {
        var (w, la, fr, tw) = Three();
        await w.Pump(1);
        var cabs = new List<(uint Node, uint Am)>();
        for (var i = 0; i < 4; i++) { cabs.Add(Cab(w, tw, "198.51.100.45")); await w.Pump(1); }   // they arrive one by one
        var rooms = cabs.Select(c => w.Room(tw, c.Node)).ToList();
        Assert.All(rooms, Assert.NotNull);
        Assert.Single(rooms.Select(r => r!.RoomId).Distinct());
        Assert.False(Matchmaker.IsFedRoomId(rooms[0]!.RoomId));
        Assert.Equal(0, la.Mm.FedCounters().Committed + fr.Mm.FedCounters().Committed + tw.Mm.FedCounters().Committed);
    }

    [Fact]
    public async Task SoloAndTeamInStoreWorlds_NeverMix()
    {
        var (w, la, fr, tw) = Three();
        await w.Pump(1);
        const string shop = "198.51.100.45";
        var x = new[] { (la, Cab(w, la, shop, InStoreSolo)), (fr, Cab(w, fr, shop, InStoreSolo)),
                        (tw, Cab(w, tw, shop, InStoreTeam)), (la, Cab(w, la, shop, InStoreTeam)) };
        await w.Pump(5);
        Assert.All(x, c => Assert.Null(w.Room(c.Item1, c.Item2.Node)));
    }

    [Fact]
    public async Task InStoreTeam_TwoTeamsOnTwoServers_OneRoom()
    {
        var (w, la, fr, tw) = Three();
        await w.Pump(1);
        const string shop = "198.51.100.45";
        var a = Cab(w, la, shop, InStoreTeam, team: true);
        var b = Cab(w, tw, shop, InStoreTeam, team: true);
        await w.Pump(5);
        var ra = w.Room(la, a.Node);
        var rb = w.Room(tw, b.Node);
        Assert.NotNull(ra);
        Assert.Equal(ra!.RoomId, rb!.RoomId);
        Assert.Equal(4, ra.Humans);
    }

    [Fact]
    public async Task PeerThatDidNotOptIn_GetsNoInStoreSearches_AndItsCabsStayLocal()
    {
        var (w, la, fr, tw) = Three(fr: false);
        await w.Pump(2);
        const string shop = "198.51.100.45";
        var x = new[] { (la, Cab(w, la, shop)), (la, Cab(w, la, shop)), (tw, Cab(w, tw, shop)), (fr, Cab(w, fr, shop)) };
        await w.Pump(5);
        Assert.Equal(0, fr.Mm.RemoteTicketCount());              // LA / Taipei never send it in-store searches
        Assert.Equal(0, la.Mm.RemoteTicketCount(fr.Key.ServerId));   // and Paris never exports its own
        Assert.Equal(0, tw.Mm.RemoteTicketCount(fr.Key.ServerId));
        Assert.All(x, c => Assert.Null(w.Room(c.Item1, c.Item2.Node)));   // 3 of 4: no full room
        var cab5 = Cab(w, la, shop);
        await w.Pump(5);
        var r = w.Room(la, cab5.Node);
        Assert.NotNull(r);   // LA + Taipei made the 4
        Assert.Null(w.Room(fr, x[3].Item2.Node));
    }

    [Fact]
    public async Task OffEverywhere_NothingChanges_InStoreNeverLeavesTheServer()
    {
        var (w, la, fr, tw) = Three(false, false, false);
        await w.Pump(2);
        const string shop = "198.51.100.45";
        Cab(w, la, shop, waited: 120); Cab(w, fr, shop, waited: 120); Cab(w, tw, shop, waited: 120); Cab(w, la, shop, waited: 120);
        await w.Pump(4);
        Assert.Equal(0, la.Mm.RemoteTicketCount() + fr.Mm.RemoteTicketCount() + tw.Mm.RemoteTicketCount());
        Assert.False(la.Mm.FedInStore);
    }

    [Fact]
    public async Task LanRealmShop_IsNotShared()
    {
        // a LAN / overlay STUN realm is one server's idea of a "store": never sent to peers
        var (w, la, fr, tw) = Three(mm: m => m.Realms = NetDiag.DefaultRealms);
        await w.Pump(1);
        Cab(w, la, "192.168.1.245"); Cab(w, fr, "192.168.1.245");
        await w.Pump(3);
        Assert.Equal(0, la.Mm.RemoteTicketCount() + fr.Mm.RemoteTicketCount() + tw.Mm.RemoteTicketCount());
    }

    private static Request.EntryMatching ShopEntry(uint node, string shopIp = "198.51.100.45")
    {
        var c = new Client { NodeId = node, PcbSerial = $"P{node}", LocId = "JPN1", GlobalIpaddress = shopIp, LocalIpaddress = $"10.245.0.{node % 200}" };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        var e = new Request.EntryMatching { ApplyId = 1, Myclient = c, MatchingTimeout = 150, Myplayer = new Player { BanapassportAmId = 2078_000_000 + node },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = InStoreSolo } };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0x100000 });
        return e;
    }

    /// <summary>A matchmaker with partial fill on (NoCpuPartner off, HumansTeamVsCpu on) whose peer hosts (lower id).</summary>
    private static Matchmaker PartialFillMm(List<string> log)
    {
        var m = new Matchmaker(fillAfter: 3, allowPartial: true, softWait: 0, seed: 1)
        {
            FedEnabled = true, FedSelfId = "srv1-z", FedInStore = true, StaleAfter = 1e6,
            InStoreFillAfter = 3, InStoreMaxFillWait = 3, MaxFillWait = 3, HumansVsCpu = true, NoCpuPartner = false,
            FedMayHostWith = _ => false,   // the peer has the lower id: it hosts
            Log = l => log.Add(l),
        };
        return m;
    }

    [Fact]
    public void ShopCabsOnPeers_MakeFour_NoShortHandedLocalRoom()
    {
        var log = new List<string>();
        var mm = PartialFillMm(log);
        var tag = NetDiag.ShopTag("ip:198.51.100.45");
        Assert.Equal(ErrorCode.Success, mm.Entry(ShopEntry(9001), 100, "198.51.100.45"));
        Assert.Equal(ErrorCode.Success, mm.Entry(ShopEntry(9002), 100, "198.51.100.45"));
        Assert.Equal(2, mm.IngestTickets("srv1-a", new[]
        {
            new FedTicketIn("t1", ShopEntry(5001), 1, new[] { PlayerConn.Default }, Array.Empty<string>()) { ShopTag = tag },
            new FedTicketIn("t2", ShopEntry(5002), 1, new[] { PlayerConn.Default }, Array.Empty<string>()) { ShopTag = tag },
        }, 101, 0));
        Assert.Null(mm.Check(9001, 104.5).Room);   // past the fill time: still no 2-vs-CPU room here
        Assert.Contains(log, l => l.StartsWith("INSTORE-FED hold") && !l.Contains("198.51.100.45"));
        // the peers' searches end (their tickets expire): local rules again
        Assert.NotNull(mm.Check(9001, 120).Room);
    }

    [Fact]
    public void FewerThanFourInTheShop_LocalRulesAsBefore()
    {
        var log = new List<string>();
        var mm = PartialFillMm(log);
        var tag = NetDiag.ShopTag("ip:198.51.100.45");
        mm.Entry(ShopEntry(9001), 100, "198.51.100.45");
        mm.Entry(ShopEntry(9002), 100, "198.51.100.45");
        mm.IngestTickets("srv1-a", new[] { new FedTicketIn("t1", ShopEntry(5001), 1, new[] { PlayerConn.Default }, Array.Empty<string>()) { ShopTag = tag } }, 101, 0);
        var room = mm.Check(9001, 104).Room;
        Assert.NotNull(room);   // 3 humans in the whole shop: LA's two get their room like before
        Assert.False(Matchmaker.IsFedRoomId(room!.RoomId));
        Assert.DoesNotContain(log, l => l.StartsWith("INSTORE-FED hold"));
    }

    [Fact]
    public async Task NodeIdClash_IsLogged()
    {
        var (w, la, fr, tw) = Three();
        await w.Pump(1);
        const string shop = "198.51.100.45";
        var a = Cab(w, la, shop);
        _node--;   // Paris hands out the same node id (NodeIdRanges off on both)
        Cab(w, fr, shop);
        await w.Pump(3);
        Assert.Contains(la.Log.Concat(fr.Log).Concat(tw.Log), l => l.Contains("INSTORE-FED") && l.Contains("NodeIdRanges"));
    }

    [Fact]
    public void TicketWithoutShopTag_IsRefused()
    {
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1) { FedEnabled = true, FedSelfId = "srv1-a", FedInStore = true };
        Request.EntryMatching E(uint node)
        {
            var c = new Client { NodeId = node, PcbSerial = $"P{node}", LocId = "JPN1", GlobalIpaddress = "198.51.100.45" };
            c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
            var e = new Request.EntryMatching { ApplyId = 1, Myclient = c, MatchingTimeout = 150, Myplayer = new Player { BanapassportAmId = 2078_000_000 + node },
                World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = InStoreSolo } };
            e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0x100000 });
            return e;
        }
        var tag = NetDiag.ShopTag("ip:198.51.100.45");
        Assert.Equal(0, mm.IngestTickets("srv1-b", new[] { new FedTicketIn("t1", E(9001), 1, new[] { PlayerConn.Default }, Array.Empty<string>()) }, 1000, 0));
        Assert.Equal(0, mm.IngestTickets("srv1-b", new[] { new FedTicketIn("t2", E(9002), 1, new[] { PlayerConn.Default }, Array.Empty<string>()) { ShopTag = "not-a-tag" } }, 1000, 0));
        Assert.Equal(1, mm.IngestTickets("srv1-b", new[] { new FedTicketIn("t3", E(9003), 1, new[] { PlayerConn.Default }, Array.Empty<string>()) { ShopTag = tag } }, 1000, 0));
        mm.FedInStore = false;
        Assert.Equal(0, mm.IngestTickets("srv1-c", new[] { new FedTicketIn("t4", E(9004), 1, new[] { PlayerConn.Default }, Array.Empty<string>()) { ShopTag = tag } }, 1000, 0));
    }

    [Fact]
    public void ShopTag_IsAHash_NotTheIp()
    {
        var t = NetDiag.ShopTag("ip:198.51.100.45");
        Assert.True(NetDiag.IsShopTag(t));
        Assert.DoesNotContain("198", t);
        Assert.NotEqual(t, NetDiag.ShopTag("ip:198.51.100.46"));
        Assert.True(NetDiag.ShopSiteFederable("ip:1.2.3.4"));
        Assert.True(NetDiag.ShopSiteFederable("shop:A"));
        Assert.False(NetDiag.ShopSiteFederable("realm:lan"));
        Assert.False(NetDiag.ShopSiteFederable("src:1.2.3.4"));
        Assert.False(NetDiag.ShopSiteFederable("unknown"));
    }

    [Fact]
    public void Defaults_AreOff_AndCrossWorldTeamRoomsUntouched()
    {
        Assert.False(new FederationConfigurations().SharedInStore);
        Assert.False(new OnlineMatchingConfigurations().CrossWorldTeamRooms);
    }
}
