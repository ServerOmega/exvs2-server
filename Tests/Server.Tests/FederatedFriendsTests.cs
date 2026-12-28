using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ServerInfinite.Common.Friends.Federated;
using ServerInfinite.Federation;
using ServerInfinite.HubPass;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-12-14] Peer-to-peer federated friends: two-home confirmation, homes, spoofing, moves, merges, presence,
/// limits, outages. All ids and names are synthetic.</summary>
public sealed class FederatedFriendsTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    // synthetic wire ids: block 2001 = server "la", 2002 = "eu", 2003 = "tw" (blocks only name where a Client got its id)
    private const uint A = 2001_000_001, C = 2001_000_002, E = 2001_000_003;
    private const uint B = 2002_000_001, D = 2002_000_002, F = 2002_000_003, G = 2002_000_004;

    private sealed class Net
    {
        public long Now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        public readonly Dictionary<string, FederatedFriends> Nodes = new();
        public readonly HashSet<string> Down = new();
        /// <summary>(from, to, op, body) -> true = the call is handled but the reply is lost.</summary>
        public Func<string, string, string, JsonObject, bool>? LoseReply;

        public FederatedFriends Add(string id, Action<FederatedFriendsConfigurations>? tweak = null, FriendStore? store = null)
        {
            var cfg = new FederatedFriendsConfigurations { Enabled = true };
            tweak?.Invoke(cfg);
            var f = new FederatedFriends(cfg, store ?? new FriendStore() { AutoTagTeam = false }, new Peers(this, id))
            {
                Now = () => DateTimeOffset.FromUnixTimeSeconds(Now),
            };
            Nodes[id] = f;
            return f;
        }

        public async Task Settle(int rounds = 8, long step = 20)
        {
            for (var i = 0; i < rounds; i++)
            {
                Now += step;
                foreach (var n in Nodes.Values.ToList()) await n.TickAsync();
            }
        }
    }

    private sealed class Peers(Net net, string self) : IFriendsPeers
    {
        public string SelfId => self;
        public string NameOf(string serverId) => serverId.ToUpperInvariant();
        public IReadOnlyList<string> FriendPeerIds() => net.Nodes.Keys.Where(k => k != self).ToList();
        public bool IsFriendPeer(string serverId) => serverId != self && net.Nodes.ContainsKey(serverId);

        public async Task<JsonObject?> CallAsync(string serverId, string op, JsonObject body, CancellationToken ct)
        {
            if (net.Down.Contains(serverId) || net.Down.Contains(self) || !net.Nodes.TryGetValue(serverId, out var n)) return null;
            var copy = (JsonObject)JsonNode.Parse(body.ToJsonString())!;
            var r = await n.HandleAsync(self, op, copy);
            if (net.LoseReply?.Invoke(self, serverId, op, copy) == true) return null;
            return (JsonObject)JsonNode.Parse(r.ToJsonString())!;
        }
    }

    private sealed class Card : IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public uint Pilot { get; }
        public Card(uint pilot) => Pilot = pilot;
        public string PassId => HubPassCrypto.PassId(_key.ExportSubjectPublicKeyInfo());

        public ProofBundle Sign(string method, string path, object? body, long unix, uint? asPilot = null)
        {
            var bytes = body is null ? Array.Empty<byte>() : JsonSerializer.SerializeToUtf8Bytes(body, Web);
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
            var item = PilotProof.Make(_key, asPilot ?? Pilot, method, path, unix, nonce, PilotProof.BodyHash(bytes));
            return ProofBundle.Of(method, path, bytes, item);
        }

        public void Dispose() => _key.Dispose();
    }

    /// <summary>What FriendsController does for an eligible player with a verified proof: find the home, run it there or forward.</summary>
    private static async Task<(int Status, JsonNode? Body)> Act(Net net, string at, Card card, string kind, object body)
    {
        var node = net.Nodes[at];
        var bundle = card.Sign("POST", "/tag/friends/" + kind, body, net.Now);
        var args = (JsonObject)JsonSerializer.SerializeToNode(body, Web)!;
        var home = await node.HomeForAsync(card.Pilot, card.PassId, bundle);
        if (home == node.SelfId)
        {
            var (s, b) = await node.ExecuteAsync(kind, card.Pilot, args, bundle);
            return (s, JsonSerializer.SerializeToNode(b, b.GetType(), Web));
        }
        return await node.ProxyAsync(home, kind, card.Pilot, args, bundle);
    }

    private static Task<(int Status, JsonNode? Body)> Request(Net net, string at, Card from, uint to) =>
        Act(net, at, from, "request", new { fromPilotId = from.Pilot, fromName = "P" + from.Pilot % 1000, toPilotId = to, source = "web" });

    private static Task<(int Status, JsonNode? Body)> Bulk(Net net, string at, Card by, string kind, params uint[] others) =>
        Act(net, at, by, kind, new { pilotId = by.Pilot, name = "P" + by.Pilot % 1000, others, deleteTagTeams = false, source = "web" });

    private static async Task<(int Status, JsonNode? Body)> List(Net net, string at, Card card, string tab = "friends")
    {
        var node = net.Nodes[at];
        var bundle = card.Sign("GET", "/tag/friends/" + card.Pilot, null, net.Now);
        var args = new JsonObject { ["tab"] = tab, ["page"] = 1, ["pageSize"] = 50 };
        var home = await node.HomeForAsync(card.Pilot, card.PassId, bundle);
        if (home == node.SelfId)
        {
            var (s, b) = await node.ExecuteAsync("list", card.Pilot, args, bundle);
            return (s, JsonSerializer.SerializeToNode(b, b.GetType(), Web));
        }
        return await node.ProxyAsync(home, "list", card.Pilot, args, bundle);
    }

    private static async Task<(int Status, object Body)> SetHome(Net net, string at, Card card, string? serverId = null) =>
        await net.Nodes[at].SetHomeAsync(card.Pilot, card.Sign("POST", "/tag/friends/home", new { pilotId = card.Pilot, serverId = serverId ?? at }, net.Now));

    private static string? Result(JsonNode? body, int i = 0) =>
        (string?)body?["result"] ?? (string?)body?["results"]?[i]?["result"];

    private static FriendLinkState? State(FederatedFriends f, FriendStore s, uint a, uint b) => s.StateOf(a, b);

    private static (Net Net, FederatedFriends La, FederatedFriends Eu, FriendStore LaStore, FriendStore EuStore) Two(
        Action<FederatedFriendsConfigurations>? la = null, Action<FederatedFriendsConfigurations>? eu = null)
    {
        var net = new Net();
        var ls = new FriendStore() { AutoTagTeam = false };
        var es = new FriendStore() { AutoTagTeam = false };
        var l = net.Add("la", la, ls);
        var e = net.Add("eu", eu, es);
        return (net, l, e, ls, es);
    }

    private static async Task Friends(Net net, Card x, string xAt, Card y, string yAt)
    {
        await List(net, yAt, y);   // both players have used their Client once (each home is claimed)
        await List(net, xAt, x);
        Assert.Equal("Sent", Result((await Request(net, xAt, x, y.Pilot)).Body));
        await net.Settle();
        Assert.Equal("Accepted", Result((await Bulk(net, yAt, y, "accept", x.Pilot)).Body));
        await net.Settle();
    }

    // ------------------------------------------------------------------ lifecycle

    [Fact]
    public async Task CrossServerFriendshipNeedsBothHomesToConfirm()
    {
        var (net, la, eu, ls, es) = Two();
        using var a = new Card(A);
        using var b = new Card(B);
        await List(net, "eu", b);   // B's first call claims eu as home

        var sent = await Request(net, "la", a, B);
        Assert.Equal(200, sent.Status);
        Assert.Equal("Sent", Result(sent.Body));
        Assert.Equal(FriendLinkState.Pending, ls.StateOf(A, B));
        Assert.Null(es.StateOf(A, B));                       // not delivered yet

        await net.Settle();
        Assert.Equal(FriendLinkState.Pending, es.StateOf(A, B));   // incoming at B's home
        Assert.Equal("incoming", eu.LinkOf(B, A)!.Phase);

        // B accepts; eu doesn't make them friends until la answers
        net.Down.Add("la");
        Assert.Equal("Accepted", Result((await Bulk(net, "eu", b, "accept", A)).Body));
        Assert.Equal(FriendLinkState.Pending, es.StateOf(A, B));
        Assert.Equal("accepting", eu.LinkOf(B, A)!.Phase);
        var listing = await List(net, "eu", b, "incoming");
        Assert.Equal("confirming", (string?)listing.Body!["items"]![0]!["delivery"]);
        await net.Settle(3);
        Assert.Equal(FriendLinkState.Pending, es.StateOf(A, B));
        Assert.Contains(eu.Outbox(), o => o.Kind == "accept" && o.Attempts > 0);

        net.Down.Clear();
        await net.Settle(12, 400);
        Assert.Equal(FriendLinkState.Friends, ls.StateOf(A, B));
        Assert.Equal(FriendLinkState.Friends, es.StateOf(A, B));
        Assert.Equal("friends", la.LinkOf(A, B)!.Phase);
        Assert.Equal("friends", eu.LinkOf(B, A)!.Phase);
        Assert.Empty(la.Outbox());
        Assert.Empty(eu.Outbox());

        var aList = await List(net, "la", a);
        Assert.Equal("EU", (string?)aList.Body!["items"]![0]!["home"]);

        // remove on one side reaches the other home
        Assert.Equal(200, (await Bulk(net, "la", a, "remove", B)).Status);
        Assert.Null(ls.StateOf(A, B));
        await net.Settle();
        Assert.Null(es.StateOf(A, B));
        Assert.Null(eu.LinkOf(B, A));
    }

    [Fact]
    public async Task LostConfirmIsResentAndBothAsksBecomeOneFriendship()
    {
        var (net, la, eu, ls, es) = Two();
        using var a = new Card(A);
        using var b = new Card(B);
        await List(net, "eu", b);
        await Request(net, "la", a, B);
        await net.Settle();
        // the confirm reply is lost once
        var lost = 0;
        net.LoseReply = (from, to, op, body) =>
        {
            if (op != "op" || (string?)body["kind"] != "confirm" || lost > 0) return false;
            lost++;
            return true;
        };
        await Bulk(net, "eu", b, "accept", A);
        await net.Settle(12, 120);
        Assert.Equal(1, lost);
        Assert.Equal("friends", la.LinkOf(A, B)!.Phase);
        Assert.Equal("friends", eu.LinkOf(B, A)!.Phase);
        Assert.Empty(eu.Outbox());

        // both send a request at the same time: becomes one friendship after the homes agree
        using var c = new Card(C);
        using var d = new Card(D);
        await List(net, "eu", d);
        await Request(net, "la", c, D);
        await Request(net, "eu", d, C);
        await net.Settle(10, 60);
        Assert.Equal(FriendLinkState.Friends, ls.StateOf(C, D));
        Assert.Equal(FriendLinkState.Friends, es.StateOf(C, D));
    }

    [Fact]
    public async Task BlockedRequestsAreDroppedSilently()
    {
        var (net, la, eu, ls, es) = Two();
        using var a = new Card(A);
        using var b = new Card(B);
        await List(net, "eu", b);
        await Bulk(net, "eu", b, "block", A);
        Assert.Equal("Sent", Result((await Request(net, "la", a, B)).Body));
        await net.Settle();
        Assert.Null(es.StateOf(A, B));                 // nothing reached B
        Assert.Equal(FriendLinkState.Pending, ls.StateOf(A, B));   // A sees a normal outgoing request (no block leak)
    }

    // ------------------------------------------------------------------ homes

    [Fact]
    public async Task HomeLookupFindsThePlayersHome()
    {
        var net = new Net();
        var la = net.Add("la");
        var eu = net.Add("eu");
        var tw = net.Add("tw");
        using var a = new Card(A);
        await List(net, "la", a);
        Assert.True(la.HomedHere(A));
        Assert.Equal("la", await tw.ResolveAsync(A));
        Assert.Equal("la", await eu.ResolveAsync(A));
        Assert.Null(await tw.ResolveAsync(B));          // nobody homes B yet

        // the Client on another server: calls go to the home (proxy) and nothing is kept there
        var viaEu = await Request(net, "eu", a, B);
        Assert.Equal(200, viaEu.Status);
        Assert.False(eu.HomedHere(A));
        Assert.Equal(FriendLinkState.Pending, ((FriendStore)typeof(FederatedFriends).GetField("_store", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(la)!).StateOf(A, B));
    }

    [Fact]
    public async Task SpoofedCardsAreRejected()
    {
        var (net, la, eu, ls, es) = Two();
        using var a = new Card(A);
        using var b = new Card(B);
        using var mallory = new Card(A);    // a different card claiming A's id
        await List(net, "la", a);
        await List(net, "eu", b);

        // through another server: the home sees the wrong card
        var r = await Request(net, "eu", mallory, B);
        Assert.Equal(403, r.Status);
        Assert.Null(es.StateOf(A, B));

        // a peer forwarding an operation with the wrong card
        var bundle = mallory.Sign("POST", "/tag/friends/request", new { fromPilotId = A, fromName = "x", toPilotId = B, source = "web" }, net.Now);
        var forged = new JsonObject
        {
            ["id"] = "op1", ["kind"] = "request", ["from"] = A, ["to"] = B, ["proof"] = bundle.ToJson(),
            ["record"] = new HomeRecord { Pilot = A, Server = "la", Card = mallory.PassId, Seq = net.Now, Proof = bundle }.ToJson(),
        };
        Assert.NotNull((await eu.HandleAsync("la", "op", forged))["error"]);
        Assert.Null(es.StateOf(A, B));

        // the right card but consent for a different target can't be reused
        var other = a.Sign("POST", "/tag/friends/request", new { fromPilotId = A, fromName = "x", toPilotId = D, source = "web" }, net.Now);
        var reuse = new JsonObject
        {
            ["id"] = "op2", ["kind"] = "request", ["from"] = A, ["to"] = B, ["proof"] = other.ToJson(), ["record"] = la.RecordOf(A)!.ToJson(),
        };
        Assert.Equal("proof", (string?)(await eu.HandleAsync("la", "op", reuse))["error"]);

        // a signed home move with the wrong card is refused by the old home
        var move = await SetHome(net, "eu", mallory);
        Assert.NotEqual(200, move.Status);
        Assert.True(la.HomedHere(A));

        // a proxied call can't be replayed
        var once = a.Sign("POST", "/tag/friends/request", new { fromPilotId = A, fromName = "x", toPilotId = B, source = "web" }, net.Now);
        var args = (JsonObject)JsonNode.Parse(once.Body)!;
        Assert.Equal(200, (await eu.ProxyAsync("la", "request", A, args, once)).Status);
        Assert.Equal(403, (await eu.ProxyAsync("la", "request", A, args, once)).Status);
        // and a proxied call must be the call the card signed
        var signed = a.Sign("POST", "/tag/friends/request", new { fromPilotId = A, fromName = "x", toPilotId = D, source = "web" }, net.Now);
        Assert.Equal(403, (await eu.ProxyAsync("la", "request", A, new JsonObject { ["fromPilotId"] = A, ["toPilotId"] = F }, signed)).Status);
    }

    [Fact]
    public async Task HomeMoveMergesTheListAndOthersFollow()
    {
        var net = new Net();
        var ls = new FriendStore() { AutoTagTeam = false };
        var es = new FriendStore() { AutoTagTeam = false };
        var la = net.Add("la", null, ls);
        var eu = net.Add("eu", null, es);
        var tw = net.Add("tw");
        using var a = new Card(A);
        using var b = new Card(B);
        using var c = new Card(C);
        await List(net, "la", a);
        await List(net, "la", c);
        await List(net, "eu", b);
        await Friends(net, a, "la", b, "eu");                       // cross-server friend
        ls.Request(A, "a", C);
        ls.Accept(C, "c", A);                                       // local friend on la
        Assert.Equal(FriendLinkState.Friends, ls.StateOf(A, C));
        ls.Block(A, E);

        var moved = await SetHome(net, "eu", a);
        Assert.Equal(200, moved.Status);
        Assert.True(eu.HomedHere(A));
        Assert.False(la.HomedHere(A));
        Assert.Equal(FriendLinkState.Friends, es.StateOf(A, B));
        Assert.Equal(FriendLinkState.Friends, es.StateOf(A, C));    // merged
        Assert.Contains(E, es.BlockedIds(A));
        Assert.Equal("friends", la.LinkOf(C, A)!.Phase);            // C (still on la) now has a cross-server friend
        Assert.Equal("eu", la.LinkOf(C, A)!.Server);

        // others find the new home; a call through the old home follows the move
        Assert.Equal("eu", await tw.ResolveAsync(A, fresh: true));
        var viaLa = await List(net, "la", a);
        Assert.Equal(200, viaLa.Status);
        await net.Settle();
        Assert.Null(eu.LinkOf(A, B));                               // A and B both live on eu now: a plain local pair
        Assert.Null(eu.LinkOf(B, A));

        // an older move can't win over a newer one
        net.Now += 60;
        Assert.Equal(200, (await SetHome(net, "tw", a)).Status);
        Assert.Equal("tw", await la.ResolveAsync(A, fresh: true));
    }

    [Fact]
    public async Task HomeMoveSucceedsWhenOldHomeIsUnreachable()
    {
        var (net, la, eu, ls, es) = Two();
        using var a = new Card(A);
        using var b = new Card(B);
        await List(net, "eu", a);
        await List(net, "la", b);
        await Friends(net, a, "eu", b, "la");
        Assert.Equal("eu", await la.ResolveAsync(A));

        net.Down.Add("eu");
        var listed = await List(net, "la", a);
        Assert.Equal(503, listed.Status);
        Assert.Equal("friends-home-unreachable", (string?)listed.Body!["error"]);

        var moved = await SetHome(net, "la", a);
        Assert.Equal(200, moved.Status);
        Assert.True(la.HomedHere(A));
        Assert.True(eu.HomedHere(A));   // old home hasn't stepped aside yet
        var after = await List(net, "la", a);
        Assert.Equal(200, after.Status);
        Assert.Equal(FriendLinkState.Friends, ls.StateOf(A, B));
    }

    [Fact]
    public async Task HomeMoveStillRefusedWhenOldHomeAnswersWithRefusal()
    {
        var (net, la, eu, ls, es) = Two();
        using var a = new Card(A);
        await List(net, "eu", a);
        Assert.Equal(200, (await SetHome(net, "eu", a)).Status);   // explicit home on eu
        await la.ResolveAsync(A, fresh: true);

        // eu is reachable and refuses a stale signed move
        var stale = a.Sign("POST", "/tag/friends/home", new { pilotId = A, serverId = "la" }, net.Now - 30);
        var moved = await la.SetHomeAsync(A, stale);
        Assert.Equal(409, moved.Status);
        Assert.False(la.HomedHere(A));
        Assert.True(eu.HomedHere(A));
    }

    [Fact]
    public async Task UnsignedOrOtherCardHomeMoveIsRejected()
    {
        var (net, la, eu, ls, es) = Two();
        using var a = new Card(A);
        using var mallory = new Card(A);
        await List(net, "eu", a);
        await List(net, "la", a);   // la learns A's card from the home record
        net.Down.Add("eu");

        var unsigned = await la.SetHomeAsync(A, ProofBundle.Of("POST", "/tag/friends/home",
            JsonSerializer.SerializeToUtf8Bytes(new { pilotId = A, serverId = "la" }, Web), "not-a-card-proof"));
        Assert.Equal(403, unsigned.Status);
        Assert.False(la.HomedHere(A));

        var other = await SetHome(net, "la", mallory);
        Assert.Equal(403, other.Status);
        Assert.False(la.HomedHere(A));
        Assert.True(eu.HomedHere(A));
    }

    [Fact]
    public async Task UnreachableHomeMoveRebuildsFromLocalCopyAndReachablePeers()
    {
        var net = new Net();
        var ls = new FriendStore() { AutoTagTeam = false };
        var es = new FriendStore() { AutoTagTeam = false };
        var ts = new FriendStore() { AutoTagTeam = false };
        var la = net.Add("la", null, ls);
        var eu = net.Add("eu", null, es);
        var tw = net.Add("tw", null, ts);
        using var a = new Card(A);
        using var b = new Card(B);
        using var c = new Card(C);
        using var g = new Card(G);
        await List(net, "eu", a);
        await List(net, "eu", c);
        await List(net, "la", b);
        await List(net, "tw", g);
        await Friends(net, a, "eu", b, "la");     // kept on la's own store
        await Friends(net, a, "eu", g, "tw");     // kept on tw
        es.Request(A, "a", C); es.Accept(C, "c", A);   // only on eu
        Assert.Equal(FriendLinkState.Friends, es.StateOf(A, C));

        net.Down.Add("eu");
        Assert.Equal(200, (await SetHome(net, "la", a)).Status);
        Assert.True(la.HomedHere(A));
        Assert.Equal(FriendLinkState.Friends, ls.StateOf(A, B));     // local copy
        Assert.Null(ls.StateOf(A, C));                               // eu-only, not yet
        await net.Settle();
        Assert.Equal(FriendLinkState.Friends, ls.StateOf(A, G));     // merged from tw
        Assert.Null(ls.StateOf(A, C));
        var listed = await List(net, "la", a);
        Assert.Equal(200, listed.Status);
    }

    [Fact]
    public async Task AcceptCompletesLocallyAfterMoveOffUnreachableHome()
    {
        var (net, la, eu, ls, es) = Two();
        using var a = new Card(A);
        using var b = new Card(B);
        await List(net, "eu", a);
        await List(net, "la", b);
        Assert.Equal("Sent", Result((await Request(net, "la", b, A)).Body));
        await net.Settle();
        Assert.Equal(FriendLinkState.Pending, es.StateOf(A, B));
        Assert.Equal(FriendLinkState.Pending, ls.StateOf(A, B));

        net.Down.Add("eu");
        Assert.Equal(503, (await List(net, "la", a)).Status);
        Assert.Equal(200, (await SetHome(net, "la", a)).Status);
        Assert.True(la.HomedHere(A));
        Assert.True(la.HomedHere(B));

        var incoming = await List(net, "la", a, "incoming");
        Assert.Equal(200, incoming.Status);
        Assert.Equal("Accepted", Result((await Bulk(net, "la", a, "accept", B)).Body));
        Assert.Equal(FriendLinkState.Friends, ls.StateOf(A, B));
        Assert.Null(la.LinkOf(A, B));   // both homed here: a plain local pair
        Assert.Empty(la.Outbox());
    }

    [Fact]
    public async Task OldHomeReturningMergesWithRemovalWins()
    {
        var net = new Net();
        var ls = new FriendStore() { AutoTagTeam = false };
        var es = new FriendStore() { AutoTagTeam = false };
        var la = net.Add("la", null, ls);
        var eu = net.Add("eu", null, es);
        using var a = new Card(A);
        using var b = new Card(B);
        using var c = new Card(C);
        await List(net, "eu", a);
        await List(net, "eu", c);
        await List(net, "la", b);
        await Friends(net, a, "eu", b, "la");
        es.Request(A, "a", C); es.Accept(C, "c", A);
        Assert.Equal(FriendLinkState.Friends, es.StateOf(A, B));
        Assert.Equal(FriendLinkState.Friends, es.StateOf(A, C));

        net.Down.Add("eu");
        Assert.Equal(200, (await SetHome(net, "la", a)).Status);
        Assert.Equal("Removed", Result((await Bulk(net, "la", a, "remove", B)).Body));
        Assert.Null(ls.StateOf(A, B));
        Assert.Null(ls.StateOf(A, C));

        net.Down.Clear();
        await net.Settle(10, 30);
        Assert.True(la.HomedHere(A));
        Assert.False(eu.HomedHere(A));                  // newer signed home won; eu stepped aside
        Assert.Null(ls.StateOf(A, B));                  // removal wins: not resurrected
        Assert.Equal(FriendLinkState.Friends, ls.StateOf(A, C));   // eu-only friend merged in
        Assert.Equal("la", await eu.ResolveAsync(A, fresh: true));
    }

    [Fact]
    public async Task OlderPerServerListsAreMergedIntoTheHome()
    {
        var net = new Net();
        var ls = new FriendStore() { AutoTagTeam = false };
        var es = new FriendStore() { AutoTagTeam = false };
        // before cross-server friends: A had a friend D on eu's own list, and C on la's
        es.Request(A, "a", D); es.Accept(D, "d", A);
        ls.Request(A, "a", C); ls.Accept(C, "c", A);
        ls.Request(A, "a", F);                                       // pending only: not merged
        var la = net.Add("la", null, ls);
        var eu = net.Add("eu", null, es);
        using var a = new Card(A);
        using var d = new Card(D);
        await List(net, "eu", d);
        await List(net, "la", a);                                    // A's first call: home la
        await net.Settle();
        Assert.Equal(FriendLinkState.Friends, ls.StateOf(A, D));     // merged from eu
        Assert.Equal(FriendLinkState.Friends, ls.StateOf(A, C));
        Assert.Equal("friends", la.LinkOf(A, D)!.Phase);
        Assert.Equal("eu", la.LinkOf(A, D)!.Server);
        Assert.Null(es.StateOf(A, F));
    }

    [Fact]
    public async Task TwoImplicitClaimsSettleOnTheEarliest()
    {
        var (net, la, eu, ls, es) = Two();
        using var a = new Card(A);
        net.Down.Add("eu");
        await List(net, "la", a);              // la claims while eu is down
        net.Down.Clear();
        net.Down.Add("la");
        net.Now += 5;
        await List(net, "eu", a);              // eu claims too (la unreachable)
        Assert.True(eu.HomedHere(A));
        es.Request(A, "a", G); es.Accept(G, "g", A);
        net.Down.Clear();
        await net.Settle(10, 30);
        Assert.True(la.HomedHere(A));          // earliest implicit claim wins
        Assert.False(eu.HomedHere(A));
        Assert.Equal(FriendLinkState.Friends, ls.StateOf(A, G));   // eu's copy merged into la
    }

    // ------------------------------------------------------------------ eligibility

    [Theory]
    [InlineData(5u, false)]
    [InlineData(9959u, false)]
    [InlineData(884_000_001u, false)]
    [InlineData(3_000_123u, false)]
    [InlineData(4_000_001u, false)]
    [InlineData(999_999u, false)]
    [InlineData(2_001_000_001u, true)]
    [InlineData(3_055_000_001u, true)]
    public void OddIdsAreLeftOut(uint pilot, bool eligible)
    {
        var net = new Net();
        Assert.Equal(eligible, net.Add("la").Eligible(pilot));
    }

    [Fact]
    public async Task OddIdsNeverCrossServers()
    {
        var (net, la, eu, ls, es) = Two();
        var r = await eu.HandleAsync("la", "op", new JsonObject { ["id"] = "x1", ["kind"] = "request", ["from"] = 884_000_001u, ["to"] = B });
        Assert.Equal("excluded", (string?)r["error"]);
        // an eligible player asking an odd id stays on the local single-server path
        using var a = new Card(A);
        await Request(net, "la", a, 33);
        await net.Settle();
        Assert.Equal(FriendLinkState.Pending, ls.StateOf(A, 33));
        Assert.Empty(la.Outbox());
        Assert.Null(la.LinkOf(A, 33));
    }

    // ------------------------------------------------------------------ presence

    [Fact]
    public async Task PresenceIsForMutualFriendsOnly()
    {
        var (net, la, eu, ls, es) = Two();
        using var a = new Card(A);
        using var b = new Card(B);
        using var e = new Card(E);
        await List(net, "la", e);
        await Friends(net, a, "la", b, "eu");
        Assert.Equal("friends", la.LinkOf(A, B)!.Phase);

        eu.NoteSeen(B);
        var first = await List(net, "la", a);
        Assert.Equal("unknown", (string?)first.Body!["items"]![0]!["presence"]);
        net.Now += 10;
        await la.RefreshPresenceAsync();
        var second = await List(net, "la", a);
        Assert.Equal("online", (string?)second.Body!["items"]![0]!["presence"]);

        // E only has a pending request to B: eu answers nothing for that pair
        await Request(net, "la", e, B);
        await net.Settle();
        net.Now += 10;
        var r = await eu.HandleAsync("la", "presence", new JsonObject { ["pairs"] = new JsonArray(new JsonObject { ["asker"] = E, ["friend"] = B }) });
        Assert.Empty((JsonArray)r["states"]!);
        // a server that isn't the asker's home gets nothing either
        var tw = net.Add("tw");
        net.Now += 10;
        var r2 = await eu.HandleAsync("tw", "presence", new JsonObject { ["pairs"] = new JsonArray(new JsonObject { ["asker"] = A, ["friend"] = B }) });
        Assert.Empty((JsonArray)r2["states"]!);
        // the pending row never shows presence
        var pending = await List(net, "la", e, "outgoing");
        Assert.Null(pending.Body!["items"]![0]!["presence"]);

        // seen at another server counts for the home
        net.Now += 120;
        la.NoteSeen(B);                       // B's card is used on la; B's home is eu
        await la.TickAsync();
        net.Now += 10;
        var r3 = await eu.HandleAsync("la", "presence", new JsonObject { ["pairs"] = new JsonArray(new JsonObject { ["asker"] = A, ["friend"] = B }) });
        Assert.Equal("online", (string?)r3["states"]![0]!["state"]);
    }

    // ------------------------------------------------------------------ limits

    [Fact]
    public async Task RateLimitsHold()
    {
        var (net, la, eu, ls, es) = Two(la: c => c.MaxNewRequestsPerSenderPerHour = 2, eu: c => c.MaxNewRequestsPerPeerPerHour = 3);
        using var a = new Card(A);
        foreach (var p in new[] { B, D, F, G }) { using var x = new Card(p); await List(net, "eu", x); }
        Assert.Equal("Sent", Result((await Request(net, "la", a, B)).Body));
        Assert.Equal("Sent", Result((await Request(net, "la", a, D)).Body));
        Assert.Equal("RefusedLimit", Result((await Request(net, "la", a, F)).Body));   // sender limit at the home

        using var c = new Card(C);
        using var e = new Card(E);
        await Request(net, "la", c, F);
        await Request(net, "la", e, G);       // 4th request from la's players this hour
        await net.Settle(4, 20);
        Assert.Equal(FriendLinkState.Pending, es.StateOf(A, B));
        Assert.Equal(FriendLinkState.Pending, es.StateOf(A, D));
        Assert.Equal(FriendLinkState.Pending, es.StateOf(C, F));
        Assert.Null(es.StateOf(E, G));                                              // peer limit: waits in la's outbox
        Assert.Contains(la.Outbox(), o => o.From == E && o.LastError == "rate-limited");
        net.Now += 3700;
        await net.Settle(3, 20);
        Assert.Equal(FriendLinkState.Pending, es.StateOf(E, G));                     // delivered next hour

        // locate is limited per peer too
        var tw = net.Add("tw", c2 => { });
        var eu2 = net.Add("eu2", c2 => c2.MaxLocatesPerPeerPerMinute = 2);
        Assert.Null((await eu2.HandleAsync("tw", "locate", new JsonObject { ["pilots"] = new JsonArray(A) }))["error"]);
        Assert.Null((await eu2.HandleAsync("tw", "locate", new JsonObject { ["pilots"] = new JsonArray(A) }))["error"]);
        Assert.Equal("rate-limited", (string?)(await eu2.HandleAsync("tw", "locate", new JsonObject { ["pilots"] = new JsonArray(A) }))["error"]);
    }

    [Fact]
    public async Task MutedPeersAndClosedHomesAreRefused()
    {
        var (net, la, eu, ls, es) = Two(eu: c => c.MutedPeers.Add("la"));
        Assert.Equal("muted", (string?)(await eu.HandleAsync("la", "locate", new JsonObject { ["pilots"] = new JsonArray(A) }))["error"]);
        var off = new Net();
        var x = off.Add("x", c => c.Enabled = false);
        Assert.Equal("off", (string?)(await x.HandleAsync("y", "locate", new JsonObject()))["error"]);
    }

    // ------------------------------------------------------------------ both modes

    [Fact]
    public void SharedModeWinsOverFederatedFriends()
    {
        var cfg = new CardServerConfig();
        cfg.Friends.Enabled = true;
        cfg.Friends.Federated.Enabled = true;
        cfg.Friends.Shared.Mode = "authority";
        Assert.NotNull(FederatedFriendsConfigurations.Conflict(cfg));
        cfg.Friends.Shared.Mode = "off";
        Assert.Null(FederatedFriendsConfigurations.Conflict(cfg));
        cfg.Friends.Federated.Enabled = false;
        cfg.Friends.Shared.Mode = "gateway";
        Assert.Null(FederatedFriendsConfigurations.Conflict(cfg));

        cfg.Friends.Federated.Enabled = true;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Options.Create(cfg));
        using var sp = services.BuildServiceProvider();
        Assert.Null(FederatedFriendsSetup.Create(sp));
    }

    [Fact]
    public void FederatedFriendsAreOnByDefaultButNeedFederation()
    {
        var cfg = new CardServerConfig();
        Assert.True(cfg.Friends.Federated.Enabled);
        Assert.Equal("off", cfg.Friends.Shared.Mode);
        Assert.Null(FederatedFriendsConfigurations.Conflict(cfg));
        Assert.Equal(new[] { 0, 3, 4, 884 }, cfg.Friends.Federated.ExcludedBlocks);
        // Federation is off by default, so a default config still builds no federated layer.
        Assert.False(cfg.Federation.Enabled);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Options.Create(cfg));
        using var sp = services.BuildServiceProvider();
        Assert.Null(FederatedFriendsSetup.Create(sp));
    }

    // ------------------------------------------------------------------ outage, outbox, sync

    [Fact]
    public async Task OutboxRetriesThroughAnOutageAndSurvivesRestart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fedfriends-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var net = new Net();
            var ls = new FriendStore(Path.Combine(dir, "la-friends.json")) { AutoTagTeam = false };
            var cfg = new FederatedFriendsConfigurations { Enabled = true };
            var la = new FederatedFriends(cfg, ls, new Peers(net, "la"), Path.Combine(dir, "la-fed.json")) { Now = () => DateTimeOffset.FromUnixTimeSeconds(net.Now) };
            net.Nodes["la"] = la;
            var eu = net.Add("eu");
            using var a = new Card(A);
            using var b = new Card(B);
            await List(net, "eu", b);
            await List(net, "la", a);
            net.Down.Add("eu");
            await Request(net, "la", a, B);
            await net.Settle(4, 30);
            var op = Assert.Single(la.Outbox());
            Assert.True(op.Attempts >= 2);
            Assert.Equal("queued", (string?)(await List(net, "la", a, "outgoing")).Body!["items"]![0]!["delivery"]);

            // restart la (same files): the request is still queued
            var ls2 = new FriendStore(Path.Combine(dir, "la-friends.json")) { AutoTagTeam = false };
            var la2 = new FederatedFriends(cfg, ls2, new Peers(net, "la"), Path.Combine(dir, "la-fed.json")) { Now = () => DateTimeOffset.FromUnixTimeSeconds(net.Now) };
            net.Nodes["la"] = la2;
            Assert.Single(la2.Outbox());
            Assert.True(la2.HomedHere(A));

            net.Down.Clear();
            await net.Settle(6, 3600);
            Assert.Empty(la2.Outbox());
            var es = (FriendStore)typeof(FederatedFriends).GetField("_store", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(eu)!;
            Assert.Equal(FriendLinkState.Pending, es.StateOf(A, B));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task SyncAfterAnOutageRepairsMissedRemovals()
    {
        var (net, la, eu, ls, es) = Two(eu: c => c.OpExpiryDays = 1);
        using var a = new Card(A);
        using var b = new Card(B);
        await Friends(net, a, "la", b, "eu");
        Assert.Equal(FriendLinkState.Friends, ls.StateOf(A, B));
        await la.SyncWithAsync("eu");                     // first sync while all is well
        net.Down.Add("la");
        await Bulk(net, "eu", b, "remove", A);
        await net.Settle(3, 60);
        net.Now += 2 * 86400;                              // eu's remove expires undelivered
        await net.Settle(1, 1);
        Assert.Empty(eu.Outbox());
        Assert.Equal(FriendLinkState.Friends, ls.StateOf(A, B));   // la still thinks they're friends
        net.Down.Clear();
        await net.Settle(3, 20);                           // eu saw la fail, so it syncs when la is back
        Assert.Null(ls.StateOf(A, B));
        Assert.Null(la.LinkOf(A, B));
    }

    [Fact]
    public async Task ExpiredRequestsAreDropped()
    {
        var (net, la, eu, ls, es) = Two();
        using var a = new Card(A);
        await List(net, "la", a);
        await Request(net, "la", a, B);          // nobody homes B: the request waits
        await net.Settle(3, 60);
        Assert.Single(la.Outbox());
        net.Now += 8 * 86400;
        await net.Settle(1, 1);
        Assert.Empty(la.Outbox());
        Assert.Null(ls.StateOf(A, B));
    }

    // ------------------------------------------------------------------ two real federation nodes (signed channel)

    private sealed class Switchboard : IFedTransport
    {
        public readonly Dictionary<string, FederationNode> ByUrl = new();
        public async Task<FedHttpResult> SendAsync(string baseUrl, string method, string path, IReadOnlyDictionary<string, string> headers, byte[] body, int timeoutMs, CancellationToken ct) =>
            ByUrl.TryGetValue(baseUrl.TrimEnd('/'), out var n) ? await n.HandleAsync(method, path, headers, body, ct) : FedHttpResult.Of(404, new JsonObject { ["error"] = "no host" });
    }

    private static FederationNode RealNode(Switchboard sw, FedKey key, int block)
    {
        var cfg = new FederationConfigurations
        {
            Enabled = true, AllowHttpPeers = true, PublicUrl = "http://127.0.0.1:" + (29000 + block),
            MasterListPeers = new MasterListPeersConfigurations { Enabled = true, ShareFriends = true, DropAfterMissedPolls = 1, DropGraceSeconds = 0, AllowHttp = true },
        };
        var node = new FederationNode(cfg, new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: block), key, sw, block, "0.8.0-test", "");
        sw.ByUrl[cfg.PublicUrl] = node;
        return node;
    }

    [Fact]
    public async Task TwoSignedNodesMakeFriendsOverTheFederationChannel()
    {
        var sw = new Switchboard();
        using var k1 = FedKey.Create();
        using var k2 = FedKey.Create();
        var n1 = RealNode(sw, k1, 2001);
        var n2 = RealNode(sw, k2, 2002);
        var cfg = new FederatedFriendsConfigurations { Enabled = true };
        var s1 = new FriendStore() { AutoTagTeam = false };
        var s2 = new FriendStore() { AutoTagTeam = false };
        var f1 = new FederatedFriends(cfg, s1, new NodeFriendsPeers(n1));
        var f2 = new FederatedFriends(cfg, s2, new NodeFriendsPeers(n2));
        n1.FriendsHandler = f1.HandleAsync; n1.FriendsCap = true;
        n2.FriendsHandler = f2.HandleAsync; n2.FriendsCap = true;
        n1.ApplyMasterList(new[] { new FederationNode.MasterListEntry(n2.SelfId, "two", "http://127.0.0.1:" + (29000 + 2002), null) }, complete: true);
        n2.ApplyMasterList(new[] { new FederationNode.MasterListEntry(n1.SelfId, "one", "http://127.0.0.1:" + (29000 + 2001), null) }, complete: true);
        Assert.True(n1.OfferDescriptor(n2.Descriptor.DeepClone(), "test"));
        Assert.True(n2.OfferDescriptor(n1.Descriptor.DeepClone(), "test"));
        Assert.Contains(n2.SelfId, n1.FriendPeerIds());
        Assert.Contains(n1.SelfId, n2.FriendPeerIds());

        using var a = new Card(A);
        using var b = new Card(B);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var hb = b.Sign("GET", "/tag/friends/" + B, null, now);
        Assert.Equal(n2.SelfId, await f2.HomeForAsync(B, b.PassId, hb));
        var ha = a.Sign("POST", "/tag/friends/request", new { fromPilotId = A, fromName = "a", toPilotId = B, source = "web" }, now);
        Assert.Equal(n1.SelfId, await f1.HomeForAsync(A, a.PassId, ha));
        var (st, _) = await f1.ExecuteAsync("request", A, (JsonObject)JsonNode.Parse(ha.Body)!, ha);
        Assert.Equal(200, st);
        await f1.TickAsync();
        Assert.Equal(FriendLinkState.Pending, s2.StateOf(A, B));
        var acc = b.Sign("POST", "/tag/friends/accept", new { pilotId = B, name = "b", others = new[] { A } }, now);
        await f2.ExecuteAsync("accept", B, (JsonObject)JsonNode.Parse(acc.Body)!, acc);
        await f2.TickAsync();
        await f2.TickAsync();
        await f1.TickAsync();
        Assert.Equal(FriendLinkState.Friends, s1.StateOf(A, B));
        Assert.Equal(FriendLinkState.Friends, s2.StateOf(A, B));
        Assert.Equal("friends", f1.LinkOf(A, B)!.Phase);
        Assert.Equal("friends", f2.LinkOf(B, A)!.Phase);
    }
}
