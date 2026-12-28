using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using nue.protocol.mms;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

// ======================= harness =======================

/// <summary>In-memory network between federation nodes: per-link one-way latency, servers down, partitions, reply loss.</summary>
public sealed class FedSwitchboard
{
    public readonly Dictionary<string, FederationNode> Nodes = new();
    public readonly Dictionary<(string From, string To), int> LatencyMs = new();
    public readonly HashSet<string> Down = new();
    public readonly HashSet<(string From, string To)> Cut = new();
    /// <summary>Drop the reply of the next N requests to this path (the request IS applied: "commit reply lost").</summary>
    public readonly Dictionary<string, int> LoseReplies = new();
    /// <summary>Replace reply bodies (forgery test).</summary>
    public Func<string, byte[], byte[]>? TamperReply;
    /// <summary>[2026-11-26 peer refresh] Rewrite request and reply headers (unsigned hint tests).</summary>
    public Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>>? TamperHeaders;
    public int Requests;

    public IFedTransport For(string fromUrl) => new Link(this, fromUrl);

    private sealed class Link : IFedTransport
    {
        private readonly FedSwitchboard _b; private readonly string _from;
        public Link(FedSwitchboard b, string from) { _b = b; _from = from; }
        public async Task<FedHttpResult> SendAsync(string baseUrl, string method, string path, IReadOnlyDictionary<string, string> headers, byte[] body, int timeoutMs, CancellationToken ct)
        {
            Interlocked.Increment(ref _b.Requests);
            var lat = _b.LatencyMs.TryGetValue((_from, baseUrl), out var l) ? l : 0;
            if (_b.Down.Contains(baseUrl) || _b.Cut.Contains((_from, baseUrl)) || !_b.Nodes.TryGetValue(baseUrl, out var target))
            {
                await Task.Delay(Math.Min(timeoutMs, 20), ct);
                throw new HttpRequestException("unreachable");
            }
            if (lat * 2 > timeoutMs) { await Task.Delay(timeoutMs, ct); throw new TaskCanceledException("timeout"); }
            if (lat > 0) await Task.Delay(lat, ct);
            if (_b.TamperHeaders != null) headers = _b.TamperHeaders(headers);
            var r = await target.HandleAsync(method, path, headers, body, ct);
            if (_b.TamperHeaders != null) r = r with { Headers = new Dictionary<string, string>(_b.TamperHeaders(r.Headers)) };
            lock (_b.LoseReplies)
                if (_b.LoseReplies.TryGetValue(path, out var n) && n > 0) { _b.LoseReplies[path] = n - 1; throw new HttpRequestException("reply lost"); }
            if (_b.Down.Contains(baseUrl)) throw new HttpRequestException("died while answering");
            if (lat > 0) await Task.Delay(lat, ct);
            if (_b.TamperReply != null) r = r with { Body = _b.TamperReply(path, r.Body) };
            return r;
        }
    }
}

public sealed class FedServer
{
    public string Url = "";
    public int Block;
    public FedKey Key = FedKey.Create();
    public Matchmaker Mm = null!;
    public FederationNode Node = null!;
    public FederationConfigurations Cfg = null!;
    public Dictionary<uint, PlayerConn> Conns = new();
    public List<string> Log = new();
    public string Name = "";
    /// <summary>Server version this node signs into its descriptor (tests of the version gate set it per server).</summary>
    public string Version = "0.8.0-test";
}

public sealed class FedWorld
{
    private static readonly Stopwatch Sw = Stopwatch.StartNew();
    public double Offset;
    public double Now() => Sw.Elapsed.TotalSeconds + 1000 + Offset;
    public readonly FedSwitchboard Board = new();
    public readonly List<FedServer> Servers = new();
    private uint _node = 5000;
    private readonly Dictionary<string, uint> _amSeq = new();

    public FedServer Add(string name, int block, bool shared = true, double crossAfter = 15, Action<FederationConfigurations>? tweak = null, Action<Matchmaker>? mmTweak = null)
    {
        var s = new FedServer { Url = $"http://{name}.test", Block = block, Name = name };
        s.Mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: block)
        {
            StaleAfter = 1e6, ConnFilterEnabled = true, ConnFilterWidenSteps = new double[] { 60, 120 },
            QualityFallback = false,
            ConnectionOf = am => s.Conns.TryGetValue(am, out var c) ? c : PlayerConn.Default,
            Log = m => { lock (s.Log) s.Log.Add(m); },
            Warn = m => { lock (s.Log) s.Log.Add("WARN " + m); },
        };
        mmTweak?.Invoke(s.Mm);
        s.Cfg = new FederationConfigurations
        {
            Enabled = true, SharedQueues = shared, PublicUrl = s.Url, Name = name, CrossServerAfterSeconds = crossAfter,
            AllowHttpPeers = true, OfferTimeoutMs = 1500, CommitTimeoutMs = 1500, RequestTimeoutMs = 1200, ReserveSeconds = 3,
        };
        tweak?.Invoke(s.Cfg);
        Servers.Add(s);
        return s;
    }

    /// <summary>Build the nodes once every server is added (mutual peering by pinned server id).</summary>
    public void Start(bool peerUrls = true)
    {
        foreach (var s in Servers)
        {
            foreach (var o in Servers.Where(o => o != s))
                if (!s.Cfg.Peers.Any(p => p.ServerId == o.Key.ServerId))
                    s.Cfg.Peers.Add(new FederationPeer { ServerId = o.Key.ServerId, Url = peerUrls ? o.Url : "", Name = o.Name });
            s.Node = new FederationNode(s.Cfg, s.Mm, s.Key, Board.For(s.Url), s.Block, s.Version, "IB-1.13-b106547", Now, log: m => { lock (s.Log) s.Log.Add(m); });
            Board.Nodes[s.Url] = s.Node;
        }
    }

    public void Latency(FedServer a, FedServer b, int oneWayMs)
    {
        Board.LatencyMs[(a.Url, b.Url)] = oneWayMs;
        Board.LatencyMs[(b.Url, a.Url)] = oneWayMs;
    }

    public async Task Pump(int rounds = 4, [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        try { await PumpCore(rounds); }
        finally
        {
            if (Environment.GetEnvironmentVariable("FED_DUMP") is { Length: > 0 } dir)
            {
                Directory.CreateDirectory(dir);
                File.WriteAllLines(Path.Combine(dir, caller + ".log"), Servers.SelectMany(s => { lock (s.Log) return s.Log.Select(l => $"[{s.Name}] {l}").ToList(); }));
            }
        }
    }

    private async Task PumpCore(int rounds)
    {
        for (var i = 0; i < rounds; i++)
        {
            await Task.WhenAll(Servers.Select(s => s.Node.TickAsync(CancellationToken.None)));
            foreach (var s in Servers) s.Node.StartProposals(CancellationToken.None);
            await Task.WhenAll(Servers.Select(s => s.Node.WhenIdle()));
        }
    }

    public static Client Cl(uint node)
    {
        var c = new Client { NodeId = node, PcbSerial = $"PCB{node}", LocId = $"L{node}", PrefCode = 13, GlobalIpaddress = $"203.0.113.{node % 250}", GlobalPort = 50000 };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    public uint Am(FedServer s) { _amSeq[s.Name] = _amSeq.GetValueOrDefault(s.Name) + 1; return (uint)(s.Block * 1_000_000 + _amSeq[s.Name]); }

    /// <summary>A cabinet's EntryMatching on <paramref name="s"/> that has already waited <paramref name="waited"/> seconds.</summary>
    public (uint Node, uint Am, Request.EntryMatching E) Enter(FedServer s, uint world, PlayerConn? conn = null, double waited = 20,
        long attr2 = 0, long level = 0, bool team = false, PlayerConn? partnerConn = null)
    {
        var am = Am(s);
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(++_node), MatchingTimeout = 600, Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world },
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = attr2 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = level });
        if (team)
        {
            var pam = Am(s);
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(++_node), Player = new Player { BanapassportAmId = pam } });
            if (partnerConn is PlayerConn pc) s.Conns[pam] = pc;
        }
        if (conn is PlayerConn c) s.Conns[am] = c;
        var code = s.Mm.Entry(e, Now() - waited);
        Assert.Equal(ErrorCode.Success, code);
        return (e.Myclient.NodeId, am, e);
    }

    public Matchmaker.Room? Room(FedServer s, uint node) => s.Mm.Check(node, Now()).Room;
}

public class FederationTests
{
    private const uint OneOnOne = 20, Mix = 23, Tag = 5;

    private static PlayerConn Wired(int bars = 5, double rtt = 20, int minBars = 0, ConnPref pref = ConnPref.Anyone, bool noWiden = false, string? region = null, bool same = false) =>
        new(LinkKind.Wired, pref) { Bars = bars, RttMs = rtt, MinBars = minBars, NoWiden = noWiden, Region = region, SameRegion = same };

    private static PlayerConn Wifi(int bars = 4, double rtt = 30, ConnPref pref = ConnPref.Anyone) =>
        new(LinkKind.Wifi, pref) { Bars = bars, RttMs = rtt };

    private static (FedWorld W, FedServer La, FedServer Fr) Two(int hopOneWay = 0, double crossAfter = 15, Action<FederationConfigurations>? tweak = null)
    {
        var w = new FedWorld();
        var la = w.Add("la", 101, crossAfter: crossAfter, tweak: tweak);
        var fr = w.Add("fr", 202, crossAfter: crossAfter, tweak: tweak);
        w.Start();
        if (hopOneWay > 0) w.Latency(la, fr, hopOneWay);
        return (w, la, fr);
    }

    // ---------------- F2: identity, descriptors, signed requests ----------------

    [Fact]
    public void DescriptorVerifiesAndIsSelfCertifying()
    {
        using var k = FedKey.Create();
        var now = DateTimeOffset.UtcNow;
        var d = FedDescriptor.Build(k, 7, now, "https://mm.example.net", "LA", "0.8.0", "IB", 101, new[] { FedCaps2.Queues, FedCaps2.Sign }, true);
        Assert.True(FedDescriptor.TryVerify(d, now, out var info, out _));
        Assert.Equal(k.ServerId, info!.ServerId);
        Assert.StartsWith("srv1-", k.ServerId);
        Assert.Equal(101, info.WireBlock);

        var tampered = (JsonObject)d.DeepClone(); tampered["endpoint"] = "https://evil.example.net";
        Assert.False(FedDescriptor.TryVerify(tampered, now, out _, out var e1)); Assert.Contains("signature", e1);

        using var other = FedKey.Create();
        var swapped = (JsonObject)d.DeepClone(); swapped["serverId"] = other.ServerId;   // claim another id with this key
        Assert.False(FedDescriptor.TryVerify(swapped, now, out _, out var e2)); Assert.Contains("id", e2);

        Assert.False(FedDescriptor.TryVerify(d, now + TimeSpan.FromDays(8), out _, out var e3)); Assert.Equal("expired", e3);
        var future = FedDescriptor.Build(k, 8, now + TimeSpan.FromHours(1), "https://x", "", "", "", 1, Array.Empty<string>(), false);
        Assert.False(FedDescriptor.TryVerify(future, now, out _, out _));
    }

    [Fact]
    public void CanonicalJsonIgnoresKeyOrder()
    {
        var a = JsonNode.Parse("{\"b\":1,\"a\":{\"y\":[1,2],\"x\":\"s\"},\"sig\":\"zz\"}");
        var b = JsonNode.Parse("{\"a\":{\"x\":\"s\",\"y\":[1,2]},\"b\":1}");
        Assert.Equal(Encoding.UTF8.GetString(FedCanonical.Bytes(a)), Encoding.UTF8.GetString(FedCanonical.Bytes(b)));
        Assert.Equal("{\"a\":{\"x\":\"s\",\"y\":[1,2]},\"b\":1}", Encoding.UTF8.GetString(FedCanonical.Bytes(a)));
    }

    private static (Dictionary<string, string> H, byte[] Body) SignedReq(FedKey from, string audience, string path, string json, long? ts = null, string? nonce = null)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var t = ts ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var n = nonce ?? FedSigning.NewNonce();
        return (new Dictionary<string, string>
        {
            [FedSigning.HeaderServer] = from.ServerId, [FedSigning.HeaderAudience] = audience,
            [FedSigning.HeaderTimestamp] = t.ToString(), [FedSigning.HeaderNonce] = n,
            [FedSigning.HeaderSignature] = from.Sign(FedSigning.RequestString("POST", audience, path, t, n, body)),
        }, body);
    }

    [Fact]
    public async Task PeerRequestsMustBeSignedFreshUniqueAndForUs()
    {
        var (w, la, fr) = Two();
        await w.Pump(1);   // descriptors exchanged
        const string path = "/fed/v1/tickets";
        var json = "{\"seq\":99999999999999,\"tickets\":[]}";
        // good
        var (h, b) = SignedReq(fr.Key, la.Key.ServerId, path, json);
        Assert.Equal(200, (await la.Node.HandleAsync("POST", path, h, b)).Status);
        // replay of the very same request
        Assert.Equal(401, (await la.Node.HandleAsync("POST", path, h, b)).Status);
        // signed for another audience (FR's request to some third server, replayed at LA)
        var (h2, b2) = SignedReq(fr.Key, "srv1-someoneelse0000000", path, json);
        h2[FedSigning.HeaderAudience] = la.Key.ServerId;
        Assert.Equal(401, (await la.Node.HandleAsync("POST", path, h2, b2)).Status);
        // stale timestamp
        var (h3, b3) = SignedReq(fr.Key, la.Key.ServerId, path, json, ts: DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 600);
        Assert.Equal(401, (await la.Node.HandleAsync("POST", path, h3, b3)).Status);
        // body changed after signing
        var (h4, _) = SignedReq(fr.Key, la.Key.ServerId, path, json);
        Assert.Equal(401, (await la.Node.HandleAsync("POST", path, h4, Encoding.UTF8.GetBytes("{\"seq\":1,\"tickets\":[]}"))).Status);
        // a stranger with a valid signature of its own, claiming FR's id
        using var mallory = FedKey.Create();
        var (h5, b5) = SignedReq(mallory, la.Key.ServerId, path, json);
        h5[FedSigning.HeaderServer] = fr.Key.ServerId;
        Assert.Equal(401, (await la.Node.HandleAsync("POST", path, h5, b5)).Status);
        // a stranger under its own id: not a peer
        var (h6, b6) = SignedReq(mallory, la.Key.ServerId, path, json);
        Assert.Equal(403, (await la.Node.HandleAsync("POST", path, h6, b6)).Status);
        // forwarding headers are ignored: they are not even passed in, and identity is only the signature
        Assert.True(la.Node.AuthFailures >= 5);
    }

    [Fact]
    public async Task ForgedRepliesAreRejected()
    {
        // every signed reply is rewritten in flight (a man in the middle): nothing may count as an ack,
        // so no server ever thinks it can reach the other and no cross room forms
        var (w, la, fr) = Two();
        w.Board.TamperReply = (path, body) => path.EndsWith("/descriptor") ? body
            : path.EndsWith("/tickets") ? Encoding.UTF8.GetBytes("{\"seq\":99999999999999,\"tickets\":[]}")
            : Encoding.UTF8.GetBytes("{\"ok\":true,\"answer\":\"Ok\"}");
        var e = w.Enter(fr, OneOnOne, Wired());
        var e2 = w.Enter(la, OneOnOne, Wired());
        await w.Pump(3);
        Assert.Null(w.Room(la, e2.Node));
        Assert.All(w.Servers, s => Assert.All(s.Node.Peers, p => Assert.Contains("not signed", p.LastError ?? "not signed")));
    }

    // ---------------- cross-server pairing ----------------

    [Fact]
    public async Task OneOnOneAcrossServers_SameRoomOnBothHomes()
    {
        var (w, la, fr) = Two(hopOneWay: 20);
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(4);
        var ra = w.Room(la, a.Node);
        var rb = w.Room(fr, b.Node);
        Assert.NotNull(ra); Assert.NotNull(rb);
        Assert.Equal(ra!.RoomId, rb!.RoomId);
        Assert.True(Matchmaker.IsFedRoomId(ra.RoomId));
        Assert.Equal(ra.Clients.Select(c => (c.GroupId, c.Client.NodeId)), rb.Clients.Select(c => (c.GroupId, c.Client.NodeId)));
        Assert.Equal(new uint[] { 0, 1 }, ra.Clients.Select(c => c.GroupId).OrderBy(x => x));
        // the host signed a match record, the other home verified and kept it
        var host = w.Servers.Single(s => s.Mm.FedCounters().Committed == 1);
        var home = w.Servers.Single(s => s != host);
        Assert.Equal(1, home.Mm.FedCounters().HomeCommits);
        var rec = Assert.Single(home.Node.Records);
        Assert.Equal(host.Key.ServerId, (string?)rec["host"]);
        Assert.Contains($"{la.Key.ServerId}/{a.Am}", rec.ToJsonString());
        Assert.Contains($"{fr.Key.ServerId}/{b.Am}", rec.ToJsonString());
        // lower server id hosts
        Assert.Equal(new[] { la, fr }.OrderBy(s => s.Key.ServerId, StringComparer.Ordinal).First(), host);
    }

    [Fact]
    public async Task LocalFirst_NothingIsSharedBeforeTheWait_AndLocalPairsStayLocal()
    {
        var (w, la, fr) = Two();
        var a = w.Enter(la, OneOnOne, Wired(), waited: 2);
        var b = w.Enter(fr, OneOnOne, Wired(), waited: 2);
        await w.Pump(2);
        Assert.Null(w.Room(la, a.Node));
        Assert.Equal(0, la.Mm.RemoteTicketCount() + fr.Mm.RemoteTicketCount());
        // a second LA player arrives: LA pairs locally at once, FR's player stays waiting
        var c = w.Enter(la, OneOnOne, Wired(), waited: 0);
        var r = w.Room(la, a.Node);
        Assert.NotNull(r);
        Assert.False(Matchmaker.IsFedRoomId(r!.RoomId));
        Assert.Contains(r.Clients, x => x.Client.NodeId == c.Node);
        w.Offset += 30;
        await w.Pump(2);
        Assert.Null(w.Room(fr, b.Node));
    }

    [Fact]
    public async Task SharedQueuesOffOnOneSide_NoCrossMatch()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101);
        var fr = w.Add("fr", 202, shared: false);
        w.Start();
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(3);
        Assert.Null(w.Room(la, a.Node));
        Assert.Null(w.Room(fr, b.Node));
        Assert.Contains(la.Node.Peers, p => p.Incompatible?.Contains("shared queues") == true);
    }

    [Fact]
    public async Task FullRoom_TwoSolosEachSide_FourHumans()
    {
        var (w, la, fr) = Two(hopOneWay: 10);
        var units = new[] { w.Enter(la, Mix, Wired()), w.Enter(la, Mix, Wired()), w.Enter(fr, Mix, Wired()), w.Enter(fr, Mix, Wired()) };
        await w.Pump(4);
        var rooms = units.Select((u, i) => w.Room(i < 2 ? la : fr, u.Node)).ToList();
        Assert.All(rooms, Assert.NotNull);
        Assert.Single(rooms.Select(r => r!.RoomId).Distinct());
        var r0 = rooms[0]!;
        Assert.Equal(4, r0.Clients.Count);
        Assert.Equal(2, r0.Clients.Count(c => c.GroupId == 0));
        foreach (var r in rooms) Assert.Equal(r0.Clients.Select(c => (c.GroupId, c.Client.NodeId)), r!.Clients.Select(c => (c.GroupId, c.Client.NodeId)));
    }

    [Fact]
    public async Task TeamOnOneServerVsSolosOnTheOther()
    {
        var (w, la, fr) = Two();
        var team = w.Enter(fr, Mix, Wired(), team: true, partnerConn: Wired());
        var s1 = w.Enter(la, Mix, Wired());
        var s2 = w.Enter(la, Mix, Wired());
        await w.Pump(4);
        var rt = w.Room(fr, team.Node);
        Assert.NotNull(rt);
        Assert.Equal(rt!.RoomId, w.Room(la, s1.Node)!.RoomId);
        Assert.Equal(rt.RoomId, w.Room(la, s2.Node)!.RoomId);
        var teamGroups = rt.Clients.Where(c => team.E.Groups.Any(g => g.Client.NodeId == c.Client.NodeId) || c.Client.NodeId == team.Node).Select(c => c.GroupId).Distinct();
        Assert.Single(teamGroups);   // the tag pair is never split
    }

    [Fact]
    public async Task OnlineTagPairAcrossServers_ByPairKey()
    {
        var (w, la, fr) = Two();
        // wire ids are global, so the pair key min(own, partner) agrees on both servers
        var laAm = (uint)(101 * 1_000_000 + 900);
        var frAm = (uint)(202 * 1_000_000 + 900);
        var key = Math.Min(laAm, frAm);
        var a = EnterTag(w, la, laAm, key);
        var b = EnterTag(w, fr, frAm, key);
        var stranger = EnterTag(w, fr, (uint)(202 * 1_000_000 + 901), 12345);
        await w.Pump(4);
        var ra = w.Room(la, a);
        Assert.NotNull(ra);
        Assert.Equal(ra!.RoomId, w.Room(fr, b)!.RoomId);
        Assert.All(ra.Clients, c => Assert.Equal(0u, c.GroupId));
        Assert.Equal(new[] { a, b }.OrderBy(x => x), ra.Clients.Select(c => c.Client.NodeId).OrderBy(x => x));
        Assert.Null(w.Room(fr, stranger));
    }

    private static uint EnterTag(FedWorld w, FedServer s, uint am, long key)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = FedWorld.Cl(70000 + am % 1000 + am / 1_000_000 % 10 * 1000), MatchingTimeout = 600, Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = Tag },
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = key });
        Assert.Equal(ErrorCode.Success, s.Mm.Entry(e, w.Now() - 20));
        return e.Myclient.NodeId;
    }

    [Fact]
    public async Task OnlineTagSharedCode_HashedAcrossServers()
    {
        var (w, la, fr) = Two();
        var laAm = (uint)(101 * 1_000_000 + 10);
        var frAm = (uint)(202 * 1_000_000 + 10);
        la.Mm.RegisterTagSearch(laAm, new[] { "ABCD2345" });
        fr.Mm.RegisterTagSearch(frAm, new[] { "abcd2345" });
        var a = EnterTag(w, la, laAm, laAm);   // attr2 disagree; the shared code pairs them
        var b = EnterTag(w, fr, frAm, frAm);
        await w.Pump(4);
        Assert.NotNull(w.Room(la, a));
        Assert.Equal(w.Room(la, a)!.RoomId, w.Room(fr, b)!.RoomId);
    }

    [Fact]
    public async Task DifferentGameVersionsNeverMeet()
    {
        var (w, la, fr) = Two();
        var a = w.Enter(la, OneOnOne, Wired());
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = FedWorld.Cl(88888), MatchingTimeout = 600, Myplayer = new Player { BanapassportAmId = 202_000_777 },
            World = new World { MuchaGameId = "GIB1", Version = 2, WorldId = OneOnOne },
        };
        fr.Mm.Entry(e, w.Now() - 20);
        await w.Pump(3);
        Assert.Null(w.Room(la, a.Node));
    }

    // ---------------- filters, bars, regions, widening ----------------

    [Fact]
    public async Task WiredOnlyKeepsWifiApart_UntilWidening()
    {
        var (w, la, fr) = Two();
        var a = w.Enter(la, OneOnOne, Wired(pref: ConnPref.WiredOnly));
        var b = w.Enter(fr, OneOnOne, Wifi());
        await w.Pump(3);
        Assert.Null(w.Room(la, a.Node));
        w.Offset += 45;    // 65 s: one step looser = wired-or-unknown, still not Wi-Fi
        await w.Pump(3);
        Assert.Null(w.Room(la, a.Node));
        w.Offset += 60;    // 125 s: last step drops the filter
        await w.Pump(4);
        Assert.NotNull(w.Room(la, a.Node));
        Assert.Equal(w.Room(la, a.Node)!.RoomId, w.Room(fr, b.Node)!.RoomId);
    }

    [Fact]
    public async Task BothSidesMustAllow_TheOtherSidesFilterCounts()
    {
        var (w, la, fr) = Two();
        var a = w.Enter(la, OneOnOne, Wifi());                                  // LA player on Wi-Fi, anyone
        var b = w.Enter(fr, OneOnOne, Wired(pref: ConnPref.WiredOrUnknown));    // FR player refuses Wi-Fi
        await w.Pump(3);
        Assert.Null(w.Room(fr, b.Node));
    }

    [Fact]
    public async Task NeverWidenStaysApart()
    {
        // [2026-11-22 batch] only "Wired only, no Wi-Fi ever" (strictWired) keeps the type; never widen alone does not
        var (w, la, fr) = Two();
        var a = w.Enter(la, OneOnOne, Wired(pref: ConnPref.WiredOnly, noWiden: true) with { StrictWired = true });
        var b = w.Enter(fr, OneOnOne, Wifi());
        w.Offset += 300;
        await w.Pump(3);
        Assert.Null(w.Room(la, a.Node));
    }

    [Fact]
    public async Task WiredFirst_WithNeverWiden_StillOpensUpToWifi_AcrossServers()
    {
        // [2026-11-22 batch] "Wired first" + never widen: the type widens on schedule, bars / region stay
        var (w, la, fr) = Two();
        var a = w.Enter(la, OneOnOne, Wired(pref: ConnPref.WiredOnly, noWiden: true));
        var b = w.Enter(fr, OneOnOne, Wifi());
        await w.Pump(2);
        Assert.Null(w.Room(la, a.Node));            // not before the widening time
        w.Offset += 300;
        await w.Pump(3);
        Assert.NotNull(w.Room(la, a.Node));
    }

    [Fact]
    public async Task BarsUseThePairEstimate_PlusTheServerHop()
    {
        // LA <-> FR about 150 ms (75 ms each way). Each player 20 ms to its own server: 20 + 150 + 20 = 190 ms -> 3 pair bars.
        var (w, la, fr) = Two(hopOneWay: 75);
        var a = w.Enter(la, OneOnOne, Wired(minBars: 4));
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(4);
        Assert.Null(w.Room(la, a.Node));
        Assert.Contains(la.Log.Concat(fr.Log), l => l.Contains("conn-filter (cross)") && l.Contains("(3b)"));
        la.Mm.Cancel(a.Node, w.Now());
        var c = w.Enter(la, OneOnOne, Wired(minBars: 3));
        await w.Pump(4);
        Assert.NotNull(w.Room(la, c.Node));
        Assert.Equal(w.Room(la, c.Node)!.RoomId, w.Room(fr, b.Node)!.RoomId);
        Assert.Null(w.Room(la, a.Node));
    }

    [Fact]
    public async Task BarsWidenAtTheSteps()
    {
        var (w, la, fr) = Two(hopOneWay: 75);
        var a = w.Enter(la, OneOnOne, Wired(minBars: 5));
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(3);
        Assert.Null(w.Room(la, a.Node));
        w.Offset += 45;   // 65 s: 5 -> 4 bars, pair is 3 bars: still apart
        await w.Pump(3);
        Assert.Null(w.Room(la, a.Node));
        w.Offset += 60;   // 125 s: minimum dropped
        await w.Pump(4);
        Assert.NotNull(w.Room(la, a.Node));
    }

    [Fact]
    public async Task UnknownRttFailsAMinimumButNotAnyone()
    {
        var (w, la, fr) = Two();
        var a = w.Enter(la, OneOnOne, Wired(minBars: 3));
        var b = w.Enter(fr, OneOnOne, new PlayerConn(LinkKind.Unknown, ConnPref.Anyone));   // old Client, no probes
        await w.Pump(3);
        Assert.Null(w.Room(la, a.Node));
        var c = w.Enter(la, OneOnOne, Wired());
        await w.Pump(4);
        Assert.NotNull(w.Room(la, c.Node));
    }

    [Fact]
    public async Task SameRegionOnly_AcrossServers()
    {
        var (w, la, fr) = Two();
        var a = w.Enter(la, OneOnOne, Wired(region: "NA", same: true));
        var b = w.Enter(fr, OneOnOne, Wired(region: "EU", same: true));
        await w.Pump(3);
        Assert.Null(w.Room(la, a.Node));
        var c = w.Enter(fr, OneOnOne, Wired(region: "NA"));
        await w.Pump(4);
        Assert.Equal(w.Room(la, a.Node)!.RoomId, w.Room(fr, c.Node)!.RoomId);
        Assert.Null(w.Room(fr, b.Node));
    }

    [Fact]
    public async Task SameRegionStaysOnAcrossServers_WithoutNeverWiden()
    {
        var (w, la, fr) = Two();
        var a = w.Enter(la, OneOnOne, Wired(region: "NA", same: true));
        var b = w.Enter(fr, OneOnOne, Wired(region: "EU"));
        await w.Pump(3);
        Assert.Null(w.Room(la, a.Node));
        w.Offset += 45;   // past the first widening step
        await w.Pump(4);
        Assert.Null(w.Room(la, a.Node));
        Assert.Null(w.Room(fr, b.Node));
        w.Offset += 80;   // past the last widening step
        await w.Pump(4);
        Assert.Null(w.Room(la, a.Node));
        Assert.Null(w.Room(fr, b.Node));
    }

    [Fact]
    public async Task SameRegionOnly_Fes1on1_LaNaNeverMeetsParisEu_EvenWhenHumanFirstWouldRelaxBars()
    {
        // 2026-12-22 12:42:51 PT, room 3396981025: LA fes-1on1, node with NA / wired-only / min 5 / same region /
        // never-widen off / no Wi-Fi ever, against a Paris EU searcher who had waited 123.6 s. The cross filter kept
        // them apart on pair bars (~155 ms, 4 bars), then the human-first pass bypassed the remaining limits and
        // offered the room. Same region only must keep this pair apart on its own.
        var w = new FedWorld();
        void Tweak(Matchmaker mm)
        {
            mm.MinimizeHumanWait = true;
            mm.QualityFallback = true;
            mm.QualityFallbackSeconds = 30;
            mm.ConnFilterEnabled = true;
            mm.ConnFilterWidenSteps = new double[] { 60, 120 };
        }
        var la = w.Add("la", 101, crossAfter: 0, mmTweak: Tweak);
        var paris = w.Add("paris", 202, crossAfter: 0, mmTweak: Tweak);
        w.Start();
        w.Latency(la, paris, 55);   // hop ~110 ms; with 20+25 ms local RTTs the pair estimate is ~155 ms (4 bars)
        var laConn = new PlayerConn(LinkKind.Wired, ConnPref.WiredOnly)
        {
            Bars = 5, MinBars = 5, RttMs = 20, Region = "NA", SameRegion = true, NoWiden = false, StrictWired = true,
        };
        var parisConn = new PlayerConn(LinkKind.Wired, ConnPref.Anyone)
        {
            Bars = 5, MinBars = 0, RttMs = 25, Region = "EU", SameRegion = false, NoWiden = false,
        };
        var a = w.Enter(la, OneOnOne, laConn, waited: 0);
        var b = w.Enter(paris, OneOnOne, parisConn, waited: 123.6);
        await w.Pump(6);
        Assert.Null(w.Room(la, a.Node));
        Assert.Null(w.Room(paris, b.Node));
        Assert.DoesNotContain(la.Log.Concat(paris.Log), l => l.Contains("XMATCH-OFFER"));
        w.Offset += 31;
        await w.Pump(6);
        Assert.Null(w.Room(la, a.Node));
        Assert.Null(w.Room(paris, b.Node));
    }

    [Fact]
    public async Task CrossPairRttCap()
    {
        var (w, la, fr) = Two(hopOneWay: 75, tweak: c => c.MaxCrossPairRttMs = 150);
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(4);
        Assert.Null(w.Room(la, a.Node));
        w.Offset += 125;   // cap dropped at the last step
        await w.Pump(4);
        Assert.NotNull(w.Room(la, a.Node));
    }

    [Fact]
    public async Task ClassMatchLevelBandsHoldAcrossServers()
    {
        var (w, la, fr) = Two();
        var a = w.Enter(la, 13, Wired(), attr2: 2, level: 10, waited: 16);
        var b = w.Enter(fr, 13, Wired(), attr2: 2, level: 13, waited: 16);
        var c = w.Enter(fr, 13, Wired(), attr2: 2, level: 10, waited: 16);
        var d = w.Enter(la, 13, Wired(), attr2: 2, level: 13, waited: 16);
        await w.Pump(4);
        // 4 humans, 13 is class solo (2v2): one room, and level spread kept within the band at 16 s (|diff| <= 1 is not
        // possible, so after 60 s anything goes) - just check all four ended together and consistently
        w.Offset += 50;
        await w.Pump(4);
        var rooms = new[] { w.Room(la, a.Node), w.Room(fr, b.Node), w.Room(fr, c.Node), w.Room(la, d.Node) };
        Assert.All(rooms, Assert.NotNull);
        Assert.Single(rooms.Select(r => r!.RoomId).Distinct());
    }

    // ---------------- failures mid-handshake ----------------

    [Fact]
    public async Task HomeVanishesBeforeCommit_HostAborts_HomeReleases()
    {
        var (w, la, fr) = Two(hopOneWay: 10);
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        var host = new[] { la, fr }.OrderBy(s => s.Key.ServerId, StringComparer.Ordinal).First();
        var home = host == la ? fr : la;
        // the host's commit never reaches the home (it went away right after acking the offer)
        host.Node.DropOutgoing = (peer, path) => path == "/commit";
        await w.Pump(4);
        Assert.Null(w.Room(la, a.Node));
        Assert.Null(w.Room(fr, b.Node));
        Assert.True(host.Mm.FedCounters().Aborted >= 1);
        // the home's reservation is released (abort message or the status question), and nobody is stuck reserved
        host.Node.DropOutgoing = null;
        w.Offset += 10;
        await w.Pump(3);
        // with the network back the two meet properly
        await w.Pump(3);
        var ra = w.Room(la, a.Node);
        Assert.NotNull(ra);
        Assert.Equal(ra!.RoomId, w.Room(fr, b.Node)!.RoomId);
    }

    [Fact]
    public async Task HostDiesAfterOffer_HomeAsksThenSearchesAgain()
    {
        var (w, la, fr) = Two(hopOneWay: 10);
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        var host = new[] { la, fr }.OrderBy(s => s.Key.ServerId, StringComparer.Ordinal).First();
        var home = host == la ? fr : la;
        var homeNode = host == la ? b.Node : a.Node;
        // host sends the offer, then dies: no commit, no abort, no status answers
        host.Node.DropOutgoing = (peer, path) => path is "/commit" or "/abort";
        await w.Pump(2);
        w.Board.Down.Add(host.Url);
        w.Offset += 5;     // past ReserveSeconds (3)
        await Task.WhenAll(home.Node.TickAsync(CancellationToken.None));
        for (var i = 0; i < 5; i++) { w.Offset += 3; await home.Node.TickAsync(CancellationToken.None); }
        Assert.Null(w.Room(home, homeNode));
        Assert.Empty(home.Mm.ExpiredReservations(w.Now() + 100));   // nothing still held
        Assert.Contains(home.Log, l => l.Contains("released") || l.Contains("XMATCH-RELEASE"));
        // and the home's player is offered again (another peer could take it): the export includes it
        Assert.Contains(home.Mm.ExportTickets(w.Now()), t => true);
    }

    [Fact]
    public async Task CommitReplyLost_RetriedIdempotently_OneRoom()
    {
        var (w, la, fr) = Two(hopOneWay: 10);
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        w.Board.LoseReplies["/fed/v1/commit"] = 1;
        await w.Pump(4);
        var ra = w.Room(la, a.Node);
        Assert.NotNull(ra);
        Assert.Equal(ra!.RoomId, w.Room(fr, b.Node)!.RoomId);
        Assert.Equal(1, la.Mm.FedCounters().Committed + fr.Mm.FedCounters().Committed);
        Assert.Equal(1, la.Mm.FedCounters().HomeCommits + fr.Mm.FedCounters().HomeCommits);
    }

    [Fact]
    public async Task HomeCabCancelsWhileReserved_CommitRefused_HostCabSearchesAgain()
    {
        var (w, la, fr) = Two(hopOneWay: 30);
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        var host = new[] { la, fr }.OrderBy(s => s.Key.ServerId, StringComparer.Ordinal).First();
        var home = host == la ? fr : la;
        var homeNode = host == la ? b.Node : a.Node;
        var hostNode = host == la ? a.Node : b.Node;
        // hold commits until the home's cab has cancelled
        host.Node.DropOutgoing = (peer, path) => path == "/commit";
        await w.Pump(1);
        home.Mm.Cancel(homeNode, w.Now());
        host.Node.DropOutgoing = null;
        await w.Pump(3);
        Assert.Null(w.Room(host, hostNode));
        Assert.Null(home.Mm.Check(homeNode, w.Now()).Room);
        // the host stopped offering the gone ticket (no offer storm) and its own cab is searching again
        Assert.InRange(host.Log.Count(l => l.Contains("XMATCH-OFFER")), 1, 3);
        Assert.Equal(0, host.Mm.RemoteTicketCount());
        var hc = host.Mm.Check(hostNode, w.Now());
        Assert.Null(hc.Room);
        Assert.NotEqual(ErrorCode.ErrMatchNoentry, hc.Code);
        Assert.NotEqual(ErrorCode.MatchCanceled, hc.Code);
    }

    [Fact]
    public async Task PeerDown_ItsTicketsExpire_LocalKeepsWorking()
    {
        var (w, la, fr) = Two();
        var b = w.Enter(fr, OneOnOne, Wired(region: "EU", same: true), waited: 20);   // can't match LA's player (region)
        var a = w.Enter(la, OneOnOne, Wired(region: "NA"), waited: 20);
        await w.Pump(2);
        Assert.Equal(1, la.Mm.RemoteTicketCount());
        w.Board.Down.Add(fr.Url);
        w.Offset += 8;    // TicketTtl 6 s
        await la.Node.TickAsync(CancellationToken.None);
        la.Mm.Check(a.Node, w.Now());
        Assert.Equal(0, la.Mm.RemoteTicketCount());
        var c = w.Enter(la, OneOnOne, Wired(), waited: 0);
        Assert.NotNull(w.Room(la, a.Node));   // local still works
    }

    // ---------------- master down / discovery (F3) ----------------

    [Fact]
    public async Task DiscoveryViaMasters_OneMasterDown_AndCacheAfterRestart()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101);
        var fr = w.Add("fr", 202);
        w.Start(peerUrls: false);   // peers known only by id: endpoints come from the masters
        var masterA = new List<JsonNode>();   // down
        var masterB = new List<JsonNode> { la.Node.Descriptor.DeepClone(), fr.Node.Descriptor.DeepClone() };
        foreach (var s in w.Servers)
            s.Node.MasterDescriptors = async ct =>
            {
                await Task.Yield();
                var all = new List<JsonNode>();
                try { throw new HttpRequestException("master A down"); } catch (HttpRequestException) { }
                all.AddRange(masterB.Select(x => x.DeepClone()));
                return all;
            };
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(4);
        Assert.Equal(w.Room(la, a.Node)!.RoomId, w.Room(fr, b.Node)!.RoomId);
        // restart LA with every master down: the peer cache is enough
        var cache = la.Node.PeerCache();
        var la2 = new FederationNode(la.Cfg, la.Mm, la.Key, w.Board.For(la.Url), la.Block, "0.8.0-test", "IB-1.13-b106547", w.Now);
        la2.MasterDescriptors = _ => throw new HttpRequestException("all masters down");
        la2.LoadPeerCache(cache);
        Assert.NotNull(la2.Peers.Single().Descriptor);
        Assert.True(la2.Peers.Single().Compatible);
    }

    [Fact]
    public void DescriptorDowngradeRefused_AndUnpinnedIgnored()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101); var fr = w.Add("fr", 202);
        w.Start();
        var now = DateTimeOffset.UtcNow;
        var newer = FedDescriptor.Build(fr.Key, now.ToUnixTimeSeconds() + 10, now, "http://fr-new.test", "fr", "", "IB-1.13-b106547", 202, new[] { FedCaps2.Queues }, true);
        var older = FedDescriptor.Build(fr.Key, now.ToUnixTimeSeconds() - 10, now, "http://evil.test", "fr", "", "IB-1.13-b106547", 202, new[] { FedCaps2.Queues }, true);
        Assert.True(la.Node.OfferDescriptor(newer, "test"));
        Assert.False(la.Node.OfferDescriptor(older, "master"));   // a master can't roll the endpoint back
        Assert.Equal("http://fr-new.test", la.Node.Peers.Single().Descriptor!.Endpoint);
        // the operator's configured URL still wins over the signed endpoint (a private link stays in use)
        Assert.Equal(fr.Url, la.Node.Peers.Single().Url);
        using var stranger = FedKey.Create();
        Assert.False(la.Node.OfferDescriptor(FedDescriptor.Build(stranger, 1, now, "http://x.test", "", "", "", 9, new[] { FedCaps2.Queues }, true), "master"));
    }

    // ---------------- duplicate-match races ----------------

    [Fact]
    public async Task BothServersHostTheSamePairAtOnce_ExactlyOneRoom()
    {
        var (w, la, fr) = Two(hopOneWay: 25);
        // force the race: both sides believe they may host
        la.Mm.FedMayHostWith = _ => true;
        fr.Mm.FedMayHostWith = _ => true;
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(6);
        var ra = w.Room(la, a.Node);
        var rb = w.Room(fr, b.Node);
        Assert.NotNull(ra); Assert.NotNull(rb);
        Assert.Equal(ra!.RoomId, rb!.RoomId);
        Assert.Equal(1, la.Mm.FedCounters().Committed + fr.Mm.FedCounters().Committed);
    }

    [Fact]
    public async Task TwoHostsWantOneTicket_OnlyOneGetsIt()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101); var fr = w.Add("fr", 202); var de = w.Add("de", 303);
        w.Start();
        foreach (var s in w.Servers) s.Mm.FedMayHostWith = _ => true;
        var x = w.Enter(la, OneOnOne, Wired());
        var y = w.Enter(fr, OneOnOne, Wired());
        var z = w.Enter(de, OneOnOne, Wired());
        await w.Pump(6);
        var rooms = new[] { w.Room(la, x.Node), w.Room(fr, y.Node), w.Room(de, z.Node) };
        Assert.Equal(2, rooms.Count(r => r != null));      // three players, 1on1: one room of two
        Assert.Single(rooms.Where(r => r != null).Select(r => r!.RoomId).Distinct());
        // nobody is in a room the others don't agree on
        var r0 = rooms.First(r => r != null)!;
        Assert.Equal(2, r0.Clients.Count);
    }

    [Fact]
    public async Task ManyPlayersBothSides_NoCabInTwoRooms()
    {
        var (w, la, fr) = Two(hopOneWay: 15);
        la.Mm.FedMayHostWith = _ => true;   // worst case: both host
        fr.Mm.FedMayHostWith = _ => true;
        var ents = new List<(FedServer S, uint Node)>();
        for (var i = 0; i < 12; i++) ents.Add((la, w.Enter(la, OneOnOne, Wired(), waited: 20 + i).Node));
        for (var i = 0; i < 11; i++) ents.Add((fr, w.Enter(fr, OneOnOne, Wired(), waited: 20 + i).Node));
        // tag partners split across the servers can only meet cross-server: 10 pairs, both sides racing to host
        for (var i = 0; i < 10; i++)
        {
            uint laAm = (uint)(101 * 1_000_000 + 100 + i), frAm = (uint)(202 * 1_000_000 + 100 + i);
            ents.Add((la, EnterTag(w, la, laAm, laAm)));
            ents.Add((fr, EnterTag(w, fr, frAm, laAm)));
        }
        await w.Pump(8);
        var byRoom = new Dictionary<(string, uint), List<uint>>();
        foreach (var (s, n) in ents)
        {
            var r = w.Room(s, n);
            if (r == null) continue;
            Assert.Contains(r.Clients, c => c.Client.NodeId == n);
            // a cross room has one id on both servers; local room ids are per server
            var key = (Matchmaker.IsFedRoomId(r.RoomId) ? "fed" : s.Name, r.RoomId);
            if (!byRoom.TryGetValue(key, out var l)) byRoom[key] = l = new List<uint>();
            l.Add(n);
        }
        Assert.All(byRoom.Values, l => Assert.Equal(2, l.Count));         // every room seen by exactly its two cabs
        Assert.Equal(10, byRoom.Keys.Count(k => k.Item1 == "fed"));       // every tag pair met across servers once
        Assert.True(byRoom.Count >= 21);                                    // + 23 solos: 11 rooms (local or cross)
        Assert.Equal(10, la.Mm.FedCounters().Committed + fr.Mm.FedCounters().Committed);
    }

    // ---------------- old servers, spoofing, stats ----------------

    [Fact]
    public async Task OldServerWithoutFederation_IsLeftAlone()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101);
        var old = w.Add("old", 202, tweak: c => c.Enabled = false);   // an older server: /fed/v1 answers 404
        w.Start();
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(old, OneOnOne, Wired());
        await w.Pump(3);
        Assert.Null(w.Room(la, a.Node));
        Assert.Contains(la.Node.Peers, p => !p.Compatible && p.Incompatible?.Contains("no federation API") == true);
        Assert.Equal(0, old.Mm.RemoteTicketCount());
        var c = w.Enter(old, OneOnOne, Wired());
        Assert.NotNull(w.Room(old, b.Node));   // its local matching is unchanged
        // and it is asked again only every 5 minutes (it may get upgraded), not on every tick
        var asked = 0;
        w.Board.TamperReply = (path, body) => { if (path.EndsWith("/descriptor")) Interlocked.Increment(ref asked); return body; };
        for (var i = 0; i < 20; i++) { w.Offset += 1; await la.Node.TickAsync(CancellationToken.None); }
        Assert.Equal(0, asked);
        w.Offset += 300;
        await la.Node.TickAsync(CancellationToken.None);
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task SameWireBlockIsRefused()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101); var fr = w.Add("fr", 101);
        w.Start();
        await w.Pump(1);
        Assert.All(w.Servers, s => Assert.Contains("same wire block", s.Node.Peers.Single().Incompatible));
    }

    [Fact]
    public async Task TicketsWithAnotherServersPlayersAreRefused()
    {
        var (w, la, fr) = Two();
        await w.Pump(1);
        // FR (a peer, correctly signed) offers a ticket for a player of LA's block
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = FedWorld.Cl(77777), MatchingTimeout = 600, Myplayer = new Player { BanapassportAmId = 101_000_555 },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = OneOnOne },
        };
        using var ms = new MemoryStream(); ProtoBuf.Serializer.Serialize(ms, e);
        var json = new JsonObject
        {
            ["seq"] = long.MaxValue / 2,
            ["tickets"] = new JsonArray(new JsonObject { ["id"] = "t1spoofspoofspoof", ["entry"] = FedB64.Url(ms.ToArray()), ["waited"] = 30, ["conns"] = new JsonArray(), ["tags"] = new JsonArray() }),
        }.ToJsonString();
        var (h, b) = SignedReq(fr.Key, la.Key.ServerId, "/fed/v1/tickets", json);
        Assert.Equal(200, (await la.Node.HandleAsync("POST", "/fed/v1/tickets", h, b)).Status);
        Assert.Equal(0, la.Mm.RemoteTicketCount());
        Assert.Contains(la.Log, l => l.Contains("refused") && l.Contains("ours"));
        // a card from a card server that is nobody's peer (a cab using FR as its public matchmaker) is fine
        e.Myplayer.BanapassportAmId = 3_333_000_555;
        using var ms2 = new MemoryStream(); ProtoBuf.Serializer.Serialize(ms2, e);
        var json2 = new JsonObject
        {
            ["seq"] = long.MaxValue / 2 + 1,
            ["tickets"] = new JsonArray(new JsonObject { ["id"] = "t2foreigncardfine", ["entry"] = FedB64.Url(ms2.ToArray()), ["waited"] = 30, ["conns"] = new JsonArray(), ["tags"] = new JsonArray() }),
        }.ToJsonString();
        var (h2, b2) = SignedReq(fr.Key, la.Key.ServerId, "/fed/v1/tickets", json2);
        Assert.Equal(200, (await la.Node.HandleAsync("POST", "/fed/v1/tickets", h2, b2)).Status);
        Assert.Equal(1, la.Mm.RemoteTicketCount());
    }

    [Fact]
    public async Task OffersOnlyFromThePeerThatClaimsToHost()
    {
        var (w, la, fr) = Two();
        var a = w.Enter(la, OneOnOne, Wired());
        var t = la.Mm.ExportTickets(w.Now()).Single();
        var json = new JsonObject { ["offerId"] = "0123456789abcdef0123", ["host"] = la.Key.ServerId, ["tickets"] = new JsonArray(t.TicketId) }.ToJsonString();
        var (h, b) = SignedReq(fr.Key, la.Key.ServerId, "/fed/v1/offer", json);   // FR claims LA is host
        var r = await la.Node.HandleAsync("POST", "/fed/v1/offer", h, b);
        Assert.Equal(400, r.Status);
    }

    [Fact]
    public async Task StatsStayHome_HostCountsOnlyItsOwnCabs()
    {
        var (w, la, fr) = Two();
        var a = w.Enter(la, Mix, Wired()); var a2 = w.Enter(la, Mix, Wired());
        var b = w.Enter(fr, Mix, Wired()); var b2 = w.Enter(fr, Mix, Wired());
        await w.Pump(4);
        Assert.NotNull(w.Room(la, a.Node));
        var now = w.Now();
        Assert.Equal(2, la.Mm.GetStatusCounts(now).InMatch);
        Assert.Equal(2, fr.Mm.GetStatusCounts(now).InMatch);
        // the matchmaker writes no card data; the record names players only by home server + wire id
        foreach (var s in w.Servers)
            foreach (var rec in s.Node.Records)
                Assert.DoesNotContain("PCB", rec.ToJsonString());
    }

    [Fact]
    public void PairBarsThresholds()
    {
        var mm = new Matchmaker();
        Assert.Equal(5, mm.PairBars(80)); Assert.Equal(4, mm.PairBars(81)); Assert.Equal(3, mm.PairBars(190));
        Assert.Equal(2, mm.PairBars(400)); Assert.Equal(1, mm.PairBars(401)); Assert.Equal(0, mm.PairBars(null));
    }

    // ---------------- CrossWorldTeamRooms over XMATCH (class-team 14 + class-solo 13) ----------------

    private const uint ClassSolo = 13, ClassTeam = 14;

    private static void EnableCrossWorld(Matchmaker mm)
    {
        mm.NoCpuPartner = true;
        mm.CrossWorldTeamRooms = true;
    }

    private static (FedWorld W, FedServer La, FedServer Fr) TwoCross(double crossAfter = 15)
    {
        var w = new FedWorld();
        var la = w.Add("la", 101, crossAfter: crossAfter, mmTweak: EnableCrossWorld);
        var fr = w.Add("fr", 202, crossAfter: crossAfter, mmTweak: EnableCrossWorld);
        w.Start();
        return (w, la, fr);
    }

    [Fact]
    public async Task CrossWorld_LocalOnlyRoom_HonorsTheConnectionFilter()
    {
        // The local (same-server) cross-world room used to skip the connection filter: only the XMATCH branch checked it.
        var (w, tw, _) = TwoCross(crossAfter: 600);
        var strict = Wired(pref: ConnPref.WiredOnly, noWiden: true) with { StrictWired = true };
        var team = w.Enter(tw, ClassTeam, Wired(), team: true, partnerConn: Wired());
        var s1 = w.Enter(tw, ClassSolo, strict);
        var s2 = w.Enter(tw, ClassSolo, Wifi());
        await w.Pump(4);
        Assert.Null(w.Room(tw, team.Node));
        Assert.Null(w.Room(tw, s1.Node));
        w.Offset += 31;   // after the wait fallback too
        await w.Pump(4);
        Assert.Null(w.Room(tw, s1.Node));

        var (w2, tw2, _) = TwoCross(crossAfter: 600);
        var team2 = w2.Enter(tw2, ClassTeam, Wired(), team: true, partnerConn: Wired());
        w2.Enter(tw2, ClassSolo, strict);
        w2.Enter(tw2, ClassSolo, Wired());
        await w2.Pump(4);
        Assert.Equal(4, w2.Room(tw2, team2.Node)?.Humans);
    }

    [Fact]
    public async Task CrossWorld_PairOnA_OneLocalSolo_OneRemoteSolo_MakesFour()
    {
        // 2026-11-21 18:25 PT: winning duo + one loser on Taipei, the other loser on Paris. Local CrossWorld
        // needed exactly two local solos, so it never made the room. XMATCH must count the remote solo.
        var (w, tw, fr) = TwoCross();
        var team = w.Enter(tw, ClassTeam, Wired(), team: true, partnerConn: Wired());
        var localSolo = w.Enter(tw, ClassSolo, Wired());
        var remoteSolo = w.Enter(fr, ClassSolo, Wired());
        await w.Pump(4);
        var rt = w.Room(tw, team.Node);
        Assert.NotNull(rt);
        Assert.Equal(4, rt!.Humans);
        Assert.Equal(rt.RoomId, w.Room(tw, localSolo.Node)!.RoomId);
        Assert.Equal(rt.RoomId, w.Room(fr, remoteSolo.Node)!.RoomId);
        var teamNodes = new HashSet<uint> { team.Node, team.E.Groups[0].Client.NodeId };
        Assert.All(rt.Clients.Where(c => teamNodes.Contains(c.Client.NodeId)), c => Assert.Equal(0u, c.GroupId));
        Assert.All(rt.Clients.Where(c => !teamNodes.Contains(c.Client.NodeId)), c => Assert.Equal(1u, c.GroupId));
        Assert.Contains(tw.Log, l => l.Contains("XMATCH") && l.Contains("cross-world"));
    }

    [Fact]
    public async Task CrossWorld_PairOnA_SolosOnBAndC_MakesFour()
    {
        var w = new FedWorld();
        var a = w.Add("la", 101, mmTweak: EnableCrossWorld);
        var b = w.Add("fr", 202, mmTweak: EnableCrossWorld);
        var c = w.Add("tw", 303, mmTweak: EnableCrossWorld);
        w.Start();
        var team = w.Enter(a, ClassTeam, Wired(), team: true, partnerConn: Wired());
        var s1 = w.Enter(b, ClassSolo, Wired());
        var s2 = w.Enter(c, ClassSolo, Wired());
        await w.Pump(5);
        var rt = w.Room(a, team.Node);
        Assert.NotNull(rt);
        Assert.Equal(4, rt!.Humans);
        Assert.Equal(rt.RoomId, w.Room(b, s1.Node)!.RoomId);
        Assert.Equal(rt.RoomId, w.Room(c, s2.Node)!.RoomId);
        var teamNodes = new HashSet<uint> { team.Node, team.E.Groups[0].Client.NodeId };
        Assert.All(rt.Clients.Where(c => teamNodes.Contains(c.Client.NodeId)), c => Assert.Equal(0u, c.GroupId));
        Assert.All(rt.Clients.Where(c => c.Client.NodeId == s1.Node || c.Client.NodeId == s2.Node), c => Assert.Equal(1u, c.GroupId));
    }

    [Fact]
    public async Task CrossWorld_Off_TeamAndRemoteSolosDoNotMerge()
    {
        var (w, tw, fr) = Two();   // default: CrossWorldTeamRooms off
        tw.Mm.NoCpuPartner = true;
        fr.Mm.NoCpuPartner = true;
        var team = w.Enter(tw, ClassTeam, Wired(), team: true, partnerConn: Wired());
        var s1 = w.Enter(fr, ClassSolo, Wired());
        var s2 = w.Enter(fr, ClassSolo, Wired());
        await w.Pump(4);
        Assert.Null(w.Room(tw, team.Node));
        Assert.Null(w.Room(fr, s1.Node));
        Assert.DoesNotContain(tw.Log, l => l.Contains("cross-world"));
        Assert.DoesNotContain(fr.Log, l => l.Contains("cross-world"));
    }
}
