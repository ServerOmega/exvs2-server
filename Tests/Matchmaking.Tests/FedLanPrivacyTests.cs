using System.Text;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using nue.protocol.mms;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>
/// [2026-11-27 security] Federation peers no longer get every searching player's LAN address in ticket batches. The
/// address still reaches a room's roster (offer answer), in-store searches keep it, and so do tickets whose players
/// share a public IP with a search the peer sent us. Unsigned requests can't use up a peer's request budget.
/// </summary>
public sealed class FedLanPrivacyTests
{
    private const uint OneOnOne = 20;

    private static (FedWorld W, FedServer La, FedServer Fr) Two()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101);
        var fr = w.Add("fr", 202);
        w.Start();
        return (w, la, fr);
    }

    private static Request.EntryMatching Entry(params (string G, string L)[] clients)
    {
        var e = new Request.EntryMatching { ApplyId = 1, World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = 23 } };
        uint n = 900;
        Client C((string G, string L) x) => new() { NodeId = ++n, PcbSerial = "P", LocId = "L", GlobalIpaddress = x.G, GlobalPort = 40000, LocalIpaddress = x.L, LocalPort = 50000 };
        e.Myclient = C(clients[0]);
        foreach (var x in clients.Skip(1)) e.Groups.Add(new Request.EntryMatching.Group { Client = C(x), Player = new Player() });
        return e;
    }

    private static byte[] Bytes(Request.EntryMatching e) { using var ms = new MemoryStream(); ProtoBuf.Serializer.Serialize(ms, e); return ms.ToArray(); }
    private static Request.EntryMatching Read(byte[] b) => ProtoBuf.Serializer.Deserialize<Request.EntryMatching>(new MemoryStream(b));
    private static FedTicketOut Ticket(Request.EntryMatching e, string? shop = null) =>
        new("t1", Bytes(e), 20, Array.Empty<PlayerConn>(), Array.Empty<string>()) { ShopTag = shop };

    [Fact]
    public void BatchEntryHidesLanAddressByDefault()
    {
        var out1 = Read(FederationNode.EntryForPeer(Ticket(Entry(("203.0.113.5", "192.168.1.72"))), new HashSet<string>()));
        Assert.Equal("0.0.0.0", out1.Myclient.LocalIpaddress);
        Assert.Equal(0u, out1.Myclient.LocalPort);
        Assert.Equal("203.0.113.5", out1.Myclient.GlobalIpaddress);   // public address unchanged
        Assert.Equal(40000u, out1.Myclient.GlobalPort);
    }

    [Fact]
    public void BatchEntryKeepsLanWhenItCanBeNeeded()
    {
        // the peer sent us a search from the same public IP (one house, two matchmakers)
        var same = Read(FederationNode.EntryForPeer(Ticket(Entry(("203.0.113.5", "192.168.1.72"))), new HashSet<string> { "203.0.113.5" }));
        Assert.Equal("192.168.1.72", same.Myclient.LocalIpaddress);
        // in-store search (one shop's LM, cabs on different matchmakers)
        var shop = Read(FederationNode.EntryForPeer(Ticket(Entry(("203.0.113.5", "192.168.1.72")), shop: new string('a', 64)), new HashSet<string>()));
        Assert.Equal("192.168.1.72", shop.Myclient.LocalIpaddress);
        // a pair from one house in one ticket
        var pair = Read(FederationNode.EntryForPeer(Ticket(Entry(("203.0.113.5", "192.168.1.72"), ("203.0.113.5", "192.168.1.71"))), new HashSet<string>()));
        Assert.Equal("192.168.1.72", pair.Myclient.LocalIpaddress);
        Assert.Equal("192.168.1.71", pair.Groups[0].Client.LocalIpaddress);
        // a pair from two houses: both hidden
        var two = Read(FederationNode.EntryForPeer(Ticket(Entry(("203.0.113.5", "192.168.1.72"), ("203.0.113.9", "10.0.0.4"))), new HashSet<string>()));
        Assert.Equal("0.0.0.0", two.Myclient.LocalIpaddress);
        Assert.Equal("0.0.0.0", two.Groups[0].Client.LocalIpaddress);
    }

    private static (Dictionary<string, string> H, byte[] Body) SignedReq(FedKey from, string audience, string path, string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var n = FedSigning.NewNonce();
        return (new Dictionary<string, string>
        {
            [FedSigning.HeaderServer] = from.ServerId, [FedSigning.HeaderAudience] = audience,
            [FedSigning.HeaderTimestamp] = t.ToString(), [FedSigning.HeaderNonce] = n,
            [FedSigning.HeaderSignature] = from.Sign(FedSigning.RequestString("POST", audience, path, t, n, body)),
        }, body);
    }

    /// <summary>What <paramref name="to"/> sends <paramref name="from"/> in a ticket batch (the reply to a signed /tickets).</summary>
    private static async Task<List<Request.EntryMatching>> BatchSeenBy(FedServer from, FedServer to, long seq)
    {
        const string path = "/fed/v1/tickets";
        var (h, b) = SignedReq(from.Key, to.Key.ServerId, path, "{\"seq\":" + seq + ",\"tickets\":[]}");
        var r = await to.Node.HandleAsync("POST", path, h, b);
        Assert.Equal(200, r.Status);
        var arr = JsonNode.Parse(r.Body)!["tickets"]!.AsArray();
        return arr.Select(x => Read(FedB64.FromUrl((string?)x!["entry"])!)).ToList();
    }

    [Fact]
    public async Task PeerBatchHasNoLanAddress_ButTheRoomRosterDoes()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101);
        var fr = w.Add("fr", 202);
        var obs = w.Add("obs", 303);   // a third peer that only looks
        w.Start();
        await w.Pump(1);
        var b = w.Enter(fr, OneOnOne);
        b.E.Myclient.LocalIpaddress = "192.168.7.20"; b.E.Myclient.LocalPort = 51000;
        // what another peer sees of FR's queue: public address yes, LAN no
        var seen = Assert.Single(await BatchSeenBy(obs, fr, 9_000_000_000_000));
        Assert.Equal(b.Node, seen.Myclient.NodeId);
        Assert.Equal("0.0.0.0", seen.Myclient.LocalIpaddress);
        Assert.Equal(b.E.Myclient.GlobalIpaddress, seen.Myclient.GlobalIpaddress);

        // once there is a real room, both homes' rosters carry each player's LAN address (as on one server)
        var a = w.Enter(la, OneOnOne);
        a.E.Myclient.LocalIpaddress = "10.1.2.3"; a.E.Myclient.LocalPort = 52000;
        await w.Pump(4);
        var ra = w.Room(la, a.Node); var rb = w.Room(fr, b.Node);
        Assert.NotNull(ra); Assert.NotNull(rb);
        Assert.Equal(ra!.RoomId, rb!.RoomId);
        foreach (var room in new[] { ra, rb })
        {
            Assert.Equal("10.1.2.3", room.Clients.Single(c => c.Client.NodeId == a.Node).Client.LocalIpaddress);
            Assert.Equal("192.168.7.20", room.Clients.Single(c => c.Client.NodeId == b.Node).Client.LocalIpaddress);
            Assert.Equal(51000u, room.Clients.Single(c => c.Client.NodeId == b.Node).Client.LocalPort);
        }
    }

    [Fact]
    public async Task SameHouseOnTwoServers_KeepsLanInBatchesAndRoom()
    {
        var (w, la, fr) = Two();
        await w.Pump(1);
        const string house = "198.51.100.77";
        var a = w.Enter(la, OneOnOne); a.E.Myclient.GlobalIpaddress = house; a.E.Myclient.LocalIpaddress = "192.168.1.72"; a.E.Myclient.LocalPort = 50001;
        var b = w.Enter(fr, OneOnOne); b.E.Myclient.GlobalIpaddress = house; b.E.Myclient.LocalIpaddress = "192.168.1.71"; b.E.Myclient.LocalPort = 50002;
        await w.Pump(4);
        var ra = w.Room(la, a.Node); var rb = w.Room(fr, b.Node);
        Assert.NotNull(ra); Assert.NotNull(rb);
        foreach (var room in new[] { ra!, rb! })
        {
            Assert.Equal("192.168.1.72", room.Clients.Single(c => c.Client.NodeId == a.Node).Client.LocalIpaddress);
            Assert.Equal("192.168.1.71", room.Clients.Single(c => c.Client.NodeId == b.Node).Client.LocalIpaddress);
        }
    }

    [Fact]
    public void FillLanCopiesOnlyIntoEmptySlotsOfTheSameNode()
    {
        var held = Matchmaker.Unit.From(Entry(("203.0.113.5", "0.0.0.0")), 0);
        held.Clients[0].LocalPort = 0;
        var fresh = Entry(("203.0.113.5", "192.168.1.72"));
        fresh.Myclient.NodeId = held.Clients[0].NodeId;
        Matchmaker.FillLanAddresses(held, fresh);
        Assert.Equal("192.168.1.72", held.Clients[0].LocalIpaddress);
        Assert.Equal(50000u, held.Clients[0].LocalPort);
        var other = Entry(("203.0.113.5", "10.9.9.9")); other.Myclient.NodeId = held.Clients[0].NodeId;
        Matchmaker.FillLanAddresses(held, other);
        Assert.Equal("192.168.1.72", held.Clients[0].LocalIpaddress);   // a real address is never overwritten
    }

    [Fact]
    public async Task UnsignedRequestsNamingAPeerDoNotUseItsBudget()
    {
        var (w, la, fr) = Two();
        await w.Pump(1);
        const string path = "/fed/v1/tickets";
        for (var i = 0; i < 300; i++)
        {
            var (h, body) = SignedReq(la.Key, fr.Key.ServerId, path, "{\"seq\":1,\"tickets\":[]}");
            h[FedSigning.HeaderSignature] = "AAAA";   // forged: names LA, not signed by LA
            Assert.NotEqual(200, (await fr.Node.HandleAsync("POST", path, h, body)).Status);
        }
        var (gh, gb) = SignedReq(la.Key, fr.Key.ServerId, path, "{\"seq\":9000000000000001,\"tickets\":[]}");
        Assert.Equal(200, (await fr.Node.HandleAsync("POST", path, gh, gb)).Status);
    }
}
