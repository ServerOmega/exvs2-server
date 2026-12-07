using Exvs2.Master.Protocol;
using nue.protocol.mms;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>
/// [2026-11-26 peer refresh] 2026-11-26 01:50 PT, live: SharedInStore was switched on Paris, then Taipei, then LA, one
/// restart each. Paris kept LA's and Taipei's pre-restart descriptors (no in-store cap) and Taipei kept LA's, because a
/// peer's descriptor was only re-read after 30 min: Paris showed 0 in-store peers until it was restarted a second time.
/// Now every request and reply carries the sender's descriptor seq (X-Fed-Desc-Seq); a peer holding an older one re-reads
/// it on the next round (at most once per 10 s), a cached descriptor is re-read on start-up, and an in-store search from a
/// peer we have as not in-store also triggers a re-read.
/// </summary>
public sealed class PeerRefreshTests
{
    private const uint InStoreSolo = 15;
    private uint _node = 9000, _am;

    private static (FedWorld W, FedServer La, FedServer Fr, FedServer Tw) Three(bool inStore)
    {
        var w = new FedWorld();
        var a = w.Add("la", 101, tweak: c => c.SharedInStore = inStore);
        var b = w.Add("fr", 202, tweak: c => c.SharedInStore = inStore);
        var c = w.Add("tw", 303, tweak: c => c.SharedInStore = inStore);
        w.Start();
        return (w, a, b, c);
    }

    private int _restarts;

    /// <summary>Restart one server like systemd would: new node, same key, its peer cache, a later clock second (new seq).</summary>
    private void Restart(FedWorld w, FedServer s, Action<FederationConfigurations>? change = null)
    {
        var cache = s.Node.PeerCache();
        change?.Invoke(s.Cfg);
        var shift = TimeSpan.FromSeconds(2 * ++_restarts);
        s.Node = new FederationNode(s.Cfg, s.Mm, s.Key, w.Board.For(s.Url), s.Block, "0.8.0-test", "IB-1.13-b106547", w.Now,
            utc: () => DateTimeOffset.UtcNow + shift, log: m => { lock (s.Log) s.Log.Add(m); });
        s.Node.LoadPeerCache(cache);
        w.Board.Nodes[s.Url] = s.Node;
    }

    private static int InStorePeers(FedServer s) => s.Node.Peers.Count(p => p.Descriptor?.Caps.Contains(FedCaps2.InStore) == true);

    private (uint Node, uint Am) Cab(FedWorld w, FedServer s, string shopIp)
    {
        var c = new Client
        {
            NodeId = ++_node, PcbSerial = $"P{_node}", LocId = "JPN1", PrefCode = 13, LocalIpaddress = $"10.245.0.{_node % 200}", LocalPort = 50000,
            GlobalIpaddress = shopIp, GlobalPort = 40000 + _node % 1000,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent,
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        var am = (uint)(2078 * 1_000_000 + ++_am);
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = c, MatchingTimeout = 150, Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = InStoreSolo },
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0x100000 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        Assert.Equal(ErrorCode.Success, s.Mm.Entry(e, w.Now() - 1, shopIp));
        return (c.NodeId, am);
    }

    private async Task SplitShopMatches(FedWorld w, FedServer la, FedServer fr, FedServer tw)
    {
        const string shop = "198.51.100.45";
        var cabs = new[] { (la, Cab(w, la, shop)), (la, Cab(w, la, shop)), (tw, Cab(w, tw, shop)), (fr, Cab(w, fr, shop)) };
        await w.Pump(5);
        var rooms = cabs.Select(x => w.Room(x.Item1, x.Item2.Node)).ToList();
        Assert.All(rooms, Assert.NotNull);
        Assert.Single(rooms.Select(r => r!.RoomId).Distinct());
        Assert.Equal(4, rooms[0]!.Humans);
    }

    [Theory]
    [InlineData("fr,tw,la")]   // tonight's live order
    [InlineData("la,fr,tw")]
    [InlineData("tw,la,fr")]
    [InlineData("la,tw,fr")]
    [InlineData("fr,la,tw")]
    [InlineData("tw,fr,la")]
    public async Task SharedInStoreTurnedOn_OneRestartEach_AnyOrder_EveryPeerSeesItInOneRound(string order)
    {
        var (w, la, fr, tw) = Three(inStore: false);
        await w.Pump(2);
        var by = new Dictionary<string, FedServer> { ["la"] = la, ["fr"] = fr, ["tw"] = tw };
        foreach (var name in order.Split(','))
        {
            Restart(w, by[name], c => c.SharedInStore = true);
            await w.Pump(1);
        }
        await w.Pump(2);   // one round to hear the new seq, one to re-read
        Assert.All(new[] { la, fr, tw }, s => Assert.Equal(2, InStorePeers(s)));
        Assert.All(new[] { la, fr, tw }, s => Assert.All(s.Node.Peers, p => Assert.False(p.RefetchDescriptor)));
        await SplitShopMatches(w, la, fr, tw);
    }

    [Fact]
    public async Task RestartWithoutChanges_PeersReReadOnce_ThenQuiet()
    {
        var (w, la, fr, tw) = Three(inStore: true);
        await w.Pump(2);
        Restart(w, fr);
        await w.Pump(6);
        // LA and Taipei each re-read Paris once (newer seq); Paris re-read both once (start-up, cache); then nothing more
        Assert.Single(la.Log, l => l.Contains("re-reading fr's descriptor"));
        Assert.Single(tw.Log, l => l.Contains("re-reading fr's descriptor"));
        Assert.DoesNotContain(fr.Log, l => l.Contains("re-reading"));   // start-up re-read is silent
        Assert.Equal(fr.Node.Peers.Count, fr.Node.Peers.Count(p => p.Descriptor != null && !p.RefetchDescriptor));
        await SplitShopMatches(w, la, fr, tw);
    }

    [Fact]
    public async Task CachedDescriptors_AreReReadOnStartUp()
    {
        var (w, la, fr, tw) = Three(inStore: false);
        await w.Pump(2);
        // LA turns in-store on while Paris is "down" (its cache keeps LA's old descriptor)
        var frCache = fr.Node.PeerCache();
        Restart(w, la, c => c.SharedInStore = true);
        Restart(w, tw, c => c.SharedInStore = true);
        await w.Pump(1);
        fr.Cfg.SharedInStore = true;
        var shift = TimeSpan.FromSeconds(60);
        fr.Node = new FederationNode(fr.Cfg, fr.Mm, fr.Key, w.Board.For(fr.Url), fr.Block, "0.8.0-test", "IB-1.13-b106547", w.Now,
            utc: () => DateTimeOffset.UtcNow + shift, log: m => { lock (fr.Log) fr.Log.Add(m); });
        fr.Node.LoadPeerCache(frCache);
        w.Board.Nodes[fr.Url] = fr.Node;
        Assert.Equal(0, InStorePeers(fr));                                   // the stale cache
        Assert.All(fr.Node.Peers, p => Assert.True(p.RefetchDescriptor));
        // even with the seq hint stripped, the start-up re-read alone fixes it in one round
        w.Board.TamperHeaders = h => h.Where(kv => kv.Key != FederationNode.HeaderDescSeq).ToDictionary(kv => kv.Key, kv => kv.Value);
        await fr.Node.TickAsync(CancellationToken.None);
        Assert.Equal(2, InStorePeers(fr));
    }

    [Fact]
    public async Task InStoreSearch_FromAPeerWeHaveAsNotInStore_TriggersReRead_WithoutTheSeqHint()
    {
        var (w, la, fr, tw) = Three(inStore: false);
        await w.Pump(2);
        w.Board.TamperHeaders = h => h.Where(kv => kv.Key != FederationNode.HeaderDescSeq).ToDictionary(kv => kv.Key, kv => kv.Value);
        // Paris restarts first (its start-up re-read still finds LA without the cap), then LA
        Restart(w, fr, c => c.SharedInStore = true);
        await w.Pump(2);
        Restart(w, la, c => c.SharedInStore = true);
        await w.Pump(2);   // LA (fresh) has Paris as in-store; Paris still has LA's old descriptor
        Assert.Equal(0, fr.Node.Peers.Count(p => p.ServerId == la.Key.ServerId && p.Descriptor!.Caps.Contains(FedCaps2.InStore)));
        Cab(w, la, "198.51.100.45");   // LA exports an in-store search to Paris
        await w.Pump(2);
        Assert.Contains(fr.Log, l => l.Contains("re-reading la's descriptor (in-store search"));
        Assert.Equal(1, fr.Node.Peers.Count(p => p.ServerId == la.Key.ServerId && p.Descriptor!.Caps.Contains(FedCaps2.InStore)));
    }

    [Fact]
    public async Task BogusHigherSeq_IsRateLimited_AndNeverRegresses()
    {
        var (w, la, fr, tw) = Three(inStore: true);
        await w.Pump(2);
        // a man in the middle claims a huge seq on every message (the header is unsigned): it can only cause a re-read,
        // at most once per 10 s per peer, and the signed descriptor that comes back is still the real one
        w.Board.TamperHeaders = h => { var d = h.ToDictionary(kv => kv.Key, kv => kv.Value); if (d.ContainsKey(FederationNode.HeaderDescSeq)) d[FederationNode.HeaderDescSeq] = "999999999999"; return d; };
        var before = la.Node.Peers.Single(p => p.ServerId == fr.Key.ServerId).Descriptor!.Seq;
        await w.Pump(8);
        Assert.Single(la.Log, l => l.Contains("re-reading fr's descriptor"));
        Assert.Equal(before, la.Node.Peers.Single(p => p.ServerId == fr.Key.ServerId).Descriptor!.Seq);
        Assert.Equal(2, InStorePeers(la));
        w.Offset += 11;   // 10 s later: one more re-read allowed
        await w.Pump(2);
        Assert.Equal(2, la.Log.Count(l => l.Contains("re-reading fr's descriptor")));
        w.Board.TamperHeaders = null;
        await SplitShopMatches(w, la, fr, tw);
    }

    [Fact]
    public async Task GarbageSeqHeader_Ignored()
    {
        var (w, la, fr, tw) = Three(inStore: true);
        await w.Pump(2);
        w.Board.TamperHeaders = h => { var d = h.ToDictionary(kv => kv.Key, kv => kv.Value); if (d.ContainsKey(FederationNode.HeaderDescSeq)) d[FederationNode.HeaderDescSeq] = "-5 or 1e99"; return d; };
        await w.Pump(3);
        Assert.DoesNotContain(la.Log, l => l.Contains("re-reading"));
    }
}
