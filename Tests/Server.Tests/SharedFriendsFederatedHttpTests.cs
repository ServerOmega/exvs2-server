using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ServerInfinite.Common.Friends.Federated;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-12-14] Federated friends through the real /tag/friends HTTP pipeline (key scope, card proofs, body
/// buffering), two servers in one process.</summary>
public sealed partial class SharedFriendsTests
{
    private sealed class LoopPeers(Dictionary<string, FederatedFriends> all, string self) : IFriendsPeers
    {
        public string SelfId => self;
        public string NameOf(string serverId) => serverId.ToUpperInvariant();
        public IReadOnlyList<string> FriendPeerIds() => all.Keys.Where(k => k != self).ToList();
        public bool IsFriendPeer(string serverId) => serverId != self && all.ContainsKey(serverId);
        public async Task<JsonObject?> CallAsync(string serverId, string op, JsonObject body, CancellationToken ct) =>
            all.TryGetValue(serverId, out var f) ? (JsonObject)JsonNode.Parse((await f.HandleAsync(self, op, (JsonObject)JsonNode.Parse(body.ToJsonString())!)).ToJsonString())! : null;
    }

    private async Task<(Node Node, FederatedFriends Fed)> StartFederated(string id, Dictionary<string, FederatedFriends> all)
    {
        var cfg = Config("fed-" + id, "off");
        cfg.Friends.Federated.Enabled = true;
        cfg.Friends.Federated.StateFile = Path.Combine(_dir, id + "-federated.json");
        var node = await Start(cfg, services: s => s.AddSingleton(sp => new FederatedFriendsHolder(
            new FederatedFriends(cfg.Friends.Federated, sp.GetRequiredService<FriendStore>(), new LoopPeers(all, id), cfg.Friends.Federated.StateFile))));
        var fed = node.App.Services.GetRequiredService<FederatedFriendsHolder>().Value!;
        all[id] = fed;
        return (node, fed);
    }

    [Fact]
    public async Task FederatedFriendsWorkThroughTheTagFriendsApi()
    {
        var all = new Dictionary<string, FederatedFriends>();
        var (la, laFed) = await StartFederated("la", all);
        var (eu, euFed) = await StartFederated("eu", all);
        var laKey = Key(la.Keys, "client").Key!;
        var euKey = Key(eu.Keys, "client").Key!;
        using var cardA = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cardB = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var caps = await Ok(await la.Http.GetAsync("/tag/friends/capabilities"));
        Assert.True(caps.GetProperty("crossServer").GetBoolean());
        Assert.Equal("la", caps.GetProperty("serverId").GetString());

        // B uses eu, A uses la
        await Ok(await Send(eu, euKey, "/tag/friends/" + B, Sign(cardB, B, "/tag/friends/" + B), post: false));
        var path = "/tag/friends/request";
        var sent = await Ok(await Send(la, laKey, path, Sign(cardA, A, path, new { fromPilotId = A, fromName = "Synthetic A", toPilotId = B, source = "web" })));
        Assert.Equal("Sent", sent.GetProperty("result").GetString());
        Assert.True(laFed.HomedHere(A));
        await laFed.TickAsync();
        Assert.Equal(FriendLinkState.Pending, eu.Local.StateOf(A, B));

        var acc = await Ok(await Send(eu, euKey, "/tag/friends/accept", Sign(cardB, B, "/tag/friends/accept", new { pilotId = B, name = "Synthetic B", others = new[] { A } })));
        Assert.Equal("Accepted", acc.GetProperty("results")[0].GetProperty("result").GetString());
        await euFed.TickAsync();
        await euFed.TickAsync();
        Assert.Equal(FriendLinkState.Friends, la.Local.StateOf(A, B));
        Assert.Equal(FriendLinkState.Friends, eu.Local.StateOf(A, B));

        // A's Client on eu: the call is forwarded to A's home (la)
        var list = await Ok(await Send(eu, euKey, "/tag/friends/" + A, Sign(cardA, A, "/tag/friends/" + A), post: false));
        var row = list.GetProperty("items")[0];
        Assert.Equal(B, row.GetProperty("pilotId").GetUInt32());
        Assert.Equal("EU", row.GetProperty("home").GetString());
        Assert.False(euFed.HomedHere(A));

        // A moves the list to eu
        var home = await Ok(await Send(eu, euKey, "/tag/friends/home", Sign(cardA, A, "/tag/friends/home", new { pilotId = A, serverId = "eu" })));
        Assert.True(home.GetProperty("moved").GetBoolean());
        Assert.True(euFed.HomedHere(A));
        Assert.False(laFed.HomedHere(A));

        // a different card for A is refused (the key store bound A to cardA)
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var spoof = await Send(la, laKey, path, Sign(other, A, path, new { fromPilotId = A, fromName = "x", toPilotId = B + 5, source = "web" }));
        Assert.False(spoof.IsSuccessStatusCode);

        // calls without a card proof keep the single-server path
        using var bare = new HttpRequestMessage(HttpMethod.Post, "/tag/friends/request");
        bare.Headers.Add("X-Tag-Secret", laKey);
        bare.Content = FedJsonBody(new { fromPilotId = 5u, fromName = "legacy", toPilotId = 7u, source = "game" });
        var legacy = await Ok(await la.Http.SendAsync(bare));
        Assert.Equal("Sent", legacy.GetProperty("result").GetString());
        Assert.Equal(FriendLinkState.Pending, la.Local.StateOf(5, 7));
    }

    private static HttpContent FedJsonBody(object body)
    {
        var c = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, Json));
        c.Headers.ContentType = new("application/json");
        return c;
    }
}
