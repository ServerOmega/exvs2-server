using System.Text;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>Regression tests: a peer's signed but malformed reply must not stop federation rounds, and a peer that took no
/// seat must not become a room's host through an empty /commit.</summary>
public class FedPeerReplyHardeningTests
{
    /// <summary>Forwards to the switchboard, except that one peer answers /tickets with a validly signed but malformed body.</summary>
    private sealed class EvilPeerTransport : IFedTransport
    {
        private readonly IFedTransport _inner; private readonly string _evilUrl; private readonly FedKey _evilKey; private readonly string _requester;
        public string EvilBody = "[]";
        public EvilPeerTransport(IFedTransport inner, string evilUrl, FedKey evilKey, string requester)
        { _inner = inner; _evilUrl = evilUrl; _evilKey = evilKey; _requester = requester; }
        public Task<FedHttpResult> SendAsync(string baseUrl, string method, string path, IReadOnlyDictionary<string, string> headers, byte[] body, int timeoutMs, CancellationToken ct)
        {
            if (baseUrl == _evilUrl && method == "POST" && path.EndsWith("/tickets"))
            {
                var b = Encoding.UTF8.GetBytes(EvilBody);
                var nonce = headers[FedSigning.HeaderNonce];
                return Task.FromResult(new FedHttpResult(200, b, new Dictionary<string, string>
                {
                    [FedSigning.HeaderServer] = _evilKey.ServerId,
                    [FedSigning.HeaderSignature] = _evilKey.Sign(FedSigning.ReplyString(_requester, nonce, 200, b)),
                }));
            }
            return _inner.SendAsync(baseUrl, method, path, headers, body, timeoutMs, ct);
        }
    }

    private static async Task<(FedWorld W, FedServer La, FedServer Fr, uint A, uint B, int TickFailures)> Run(bool evil, string evilBody)
    {
        var w = new FedWorld();
        var la = w.Add("la", 101);
        var fr = w.Add("fr", 202);
        var ev = w.Add("ev", 303);
        w.Start();
        if (evil)
        {
            foreach (var s in new[] { la, fr })
            {
                var t = new EvilPeerTransport(w.Board.For(s.Url), ev.Url, ev.Key, s.Key.ServerId) { EvilBody = evilBody };
                s.Node = new FederationNode(s.Cfg, s.Mm, s.Key, t, s.Block, s.Version, "IB-1.13-b106547", w.Now, log: m => { lock (s.Log) s.Log.Add(m); });
                w.Board.Nodes[s.Url] = s.Node;
            }
        }
        var a = w.Enter(la, 20, new PlayerConn(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 });
        var b = w.Enter(fr, 20, new PlayerConn(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 });
        var failures = 0;
        // production loop (FederationService.ExecuteAsync): TickAsync only, an exception is logged and the next tick runs
        for (var i = 0; i < 6; i++)
        {
            foreach (var s in new[] { la, fr, ev })
            {
                try { await s.Node.TickAsync(CancellationToken.None); }
                catch (Exception) { failures++; }
            }
            await Task.WhenAll(w.Servers.Select(s => s.Node.WhenIdle()));
        }
        return (w, la, fr, a.Node, b.Node, failures);
    }

    /// <summary>One peer answers /status with a validly signed but malformed "committed" body.</summary>
    private sealed class EvilStatusTransport : IFedTransport
    {
        private readonly IFedTransport _inner; private readonly string _evilUrl; private readonly FedKey _evilKey; private readonly string _requester;
        public string? Body;
        public EvilStatusTransport(IFedTransport inner, string evilUrl, FedKey evilKey, string requester)
        { _inner = inner; _evilUrl = evilUrl; _evilKey = evilKey; _requester = requester; }
        public Task<FedHttpResult> SendAsync(string baseUrl, string method, string path, IReadOnlyDictionary<string, string> headers, byte[] body, int timeoutMs, CancellationToken ct)
        {
            if (Body != null && baseUrl == _evilUrl && method == "POST" && path.EndsWith("/status"))
            {
                var b = Encoding.UTF8.GetBytes(Body);
                var nonce = headers[FedSigning.HeaderNonce];
                return Task.FromResult(new FedHttpResult(200, b, new Dictionary<string, string>
                {
                    [FedSigning.HeaderServer] = _evilKey.ServerId,
                    [FedSigning.HeaderSignature] = _evilKey.Sign(FedSigning.ReplyString(_requester, nonce, 200, b)),
                }));
            }
            return _inner.SendAsync(baseUrl, method, path, headers, body, timeoutMs, ct);
        }
    }

    [Theory]
    [InlineData(null)]   // control: the honest peer answers "unknown" and the reservation is released
    [InlineData("{\"state\":\"committed\",\"roomId\":2147483649,\"clients\":[1]}")]
    [InlineData("{\"state\":\"committed\",\"roomId\":2147483649,\"clients\":[{\"g\":0,\"c\":\"AAAA\"}]}")]
    public async Task MalformedStatusReply_ReleasesReservation(string? evilStatus)
    {
        var w = new FedWorld();
        var la = w.Add("la", 101);
        var ev = w.Add("ev", 303);
        w.Start();
        var t = new EvilStatusTransport(w.Board.For(la.Url), ev.Url, ev.Key, la.Key.ServerId) { Body = evilStatus };
        la.Node = new FederationNode(la.Cfg, la.Mm, la.Key, t, la.Block, la.Version, "IB-1.13-b106547", w.Now, log: m => { lock (la.Log) la.Log.Add(m); });
        w.Board.Nodes[la.Url] = la.Node;
        await la.Node.TickAsync(CancellationToken.None);
        await ev.Node.TickAsync(CancellationToken.None);
        var a = w.Enter(la, 20, new PlayerConn(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 });
        var ticket = Assert.Single(la.Mm.ExportTickets(w.Now())).TicketId;
        // ev (an authenticated peer) reserves la's ticket with a normal signed /offer
        var offer = Guid.NewGuid().ToString("N");
        var json = $"{{\"offerId\":\"{offer}\",\"host\":\"{ev.Key.ServerId}\",\"roomId\":2147483649,\"world\":20,\"tickets\":[\"{ticket}\"]}}";
        var bodyBytes = Encoding.UTF8.GetBytes(json);
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var nonce = FedSigning.NewNonce();
        var h = new Dictionary<string, string>
        {
            [FedSigning.HeaderServer] = ev.Key.ServerId, [FedSigning.HeaderAudience] = la.Key.ServerId,
            [FedSigning.HeaderTimestamp] = ts.ToString(), [FedSigning.HeaderNonce] = nonce,
            [FedSigning.HeaderSignature] = ev.Key.Sign(FedSigning.RequestString("POST", la.Key.ServerId, "/fed/v1/offer", ts, nonce, bodyBytes)),
        };
        var r = await la.Node.HandleAsync("POST", "/fed/v1/offer", h, bodyBytes);
        Assert.Equal(200, r.Status);
        Assert.Contains("ack", Encoding.UTF8.GetString(r.Body));
        var failures = 0;
        for (var i = 0; i < 6; i++)
        {
            w.Offset += 5;   // past ReserveSeconds (3 s in the harness) each round
            try { await la.Node.TickAsync(CancellationToken.None); } catch (Exception) { failures++; }
            await ev.Node.TickAsync(CancellationToken.None);
        }
        // after 30 s the reservation must have been released (host "unknown", or 3 tries) and the search free again
        Assert.Empty(la.Mm.ExpiredReservations(w.Now()));
        Assert.Equal(0, failures);
    }

    private static (Dictionary<string, string> H, byte[] B) Signed(FedKey from, string audience, string path, string json)
    {
        var b = Encoding.UTF8.GetBytes(json);
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var nonce = FedSigning.NewNonce();
        return (new Dictionary<string, string>
        {
            [FedSigning.HeaderServer] = from.ServerId, [FedSigning.HeaderAudience] = audience,
            [FedSigning.HeaderTimestamp] = ts.ToString(), [FedSigning.HeaderNonce] = nonce,
            [FedSigning.HeaderSignature] = from.Sign(FedSigning.RequestString("POST", audience, path, ts, nonce, b)),
        }, b);
    }

    [Fact]
    public async Task EmptyCommit_ByUninvolvedPeer_DoesNotTakeOverRoomHost()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101);
        var fr = w.Add("fr", 202);
        var ev = w.Add("ev", 303);
        w.Start();
        await w.Pump(1);
        var a = w.Enter(la, 20, new PlayerConn(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 });
        var b = w.Enter(fr, 20, new PlayerConn(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 });
        await w.Pump(4);
        var room = w.Room(la, a.Node);
        Assert.NotNull(room);
        var view = la.Mm.CurrentRoomOf(a.Am, w.Now());
        Assert.NotNull(view);
        var hostBefore = view!.HostServer;
        var laSeatPk = view.Seats.Single(s => s.You).PilotKey!;
        // ev has no seat in this room and is not its host: its drop report is refused
        var drop = $"{{\"roomId\":{room!.RoomId},\"pks\":[\"{laSeatPk}\"]}}";
        var (h1, b1) = Signed(ev.Key, la.Key.ServerId, "/fed/v1/drop", drop);
        Assert.Contains("\"ok\":false", Encoding.UTF8.GetString((await la.Node.HandleAsync("POST", "/fed/v1/drop", h1, b1)).Body));
        // ev sends a /commit for the room with NO tickets (takes no seat), any offer id, any one-cab roster
        using var ms = new MemoryStream();
        ProtoBuf.Serializer.Serialize(ms, FedWorld.Cl(424242));
        var commit = $"{{\"offerId\":\"{Guid.NewGuid():N}\",\"host\":\"{ev.Key.ServerId}\",\"roomId\":{room.RoomId}," +
                     $"\"clients\":[{{\"g\":0,\"c\":\"{FedB64.Url(ms.ToArray())}\"}}],\"tickets\":[]}}";
        var (h2, b2) = Signed(ev.Key, la.Key.ServerId, "/fed/v1/commit", commit);
        Assert.Equal(200, (await la.Node.HandleAsync("POST", "/fed/v1/commit", h2, b2)).Status);
        var after = la.Mm.CurrentRoomOf(a.Am, w.Now())!;
        var (h3, b3) = Signed(ev.Key, la.Key.ServerId, "/fed/v1/drop", drop);
        var dropAfter = Encoding.UTF8.GetString((await la.Node.HandleAsync("POST", "/fed/v1/drop", h3, b3)).Body);
        var seatAfter = la.Mm.CurrentRoomOf(a.Am, w.Now())!.Seats.Single(s => s.You);
        // the room's host must not change because a peer that took no seat said so, and its drop report stays refused
        Assert.True(after.HostServer == hostBefore && dropAfter.Contains("\"ok\":false") && !seatAfter.Dropped,
            $"host {hostBefore} -> {after.HostServer}; ev drop of OUR seat after forged commit: {dropAfter}; our seat dropped={seatAfter.Dropped}, room ended={la.Mm.CurrentRoomOf(a.Am, w.Now())!.Ended}");
    }

    [Fact]
    public async Task HonestThirdPeer_CrossRoomForms()
    {
        var (w, la, fr, a, b, failures) = await Run(evil: false, "");
        Assert.Equal(0, failures);
        Assert.NotNull(w.Room(la, a));
        Assert.NotNull(w.Room(fr, b));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"seq\":\"x\",\"tickets\":[]}")]
    public async Task MalformedSignedTicketReply_FromOnePeer_DoesNotStopOtherCrossRooms(string evilBody)
    {
        var (w, la, fr, a, b, failures) = await Run(evil: true, evilBody);
        // one peer's signed-but-malformed /tickets reply must not stop the round: la and fr still form their room
        Assert.NotNull(w.Room(la, a));
        Assert.NotNull(w.Room(fr, b));
        Assert.Equal(0, failures);
    }
}
