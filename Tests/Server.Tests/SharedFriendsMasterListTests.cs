using System.Net;
using System.Security.Cryptography;
using Exvs2.Master.Protocol;
using Microsoft.Extensions.DependencyInjection;
using ServerInfinite.Common.Friends;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-12-13 master-list peers] Shared friends between servers on one trusted master list, with no issued gateway key.</summary>
public sealed partial class SharedFriendsTests
{
    private sealed class NoTransport : IFedTransport
    {
        public Task<FedHttpResult> SendAsync(string baseUrl, string method, string path, IReadOnlyDictionary<string, string> headers, byte[] body, int timeoutMs, CancellationToken ct) =>
            Task.FromResult(FedHttpResult.Of(404, new System.Text.Json.Nodes.JsonObject { ["error"] = "test" }));
    }

    private static FederationNode FedNode(CardServerConfig cfg, FedKey key, int block)
    {
        cfg.Federation.Enabled = true;
        cfg.Federation.SharedQueues = true;
        cfg.Federation.AllowHttpPeers = true;
        cfg.Federation.PublicUrl = "http://127.0.0.1:" + (28000 + block);
        cfg.Federation.MasterListPeers = new MasterListPeersConfigurations { Enabled = true, ShareFriends = true, DropAfterMissedPolls = 1, DropGraceSeconds = 0, AllowHttp = true };
        return new FederationNode(cfg.Federation, new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: block), key, new NoTransport(), block, "0.8.0-test", "");
    }

    private static void Lists(FederationNode node, FederationNode other)
    {
        node.ApplyMasterList(new[] { new FederationNode.MasterListEntry(other.SelfId, "peer", "http://127.0.0.1:28080", null) }, complete: true);
        Assert.True(node.OfferDescriptor(other.Descriptor.DeepClone(), "test"));
    }

    [Fact]
    public async Task MasterListPeersShareFriendsWithoutAnIssuedGatewayKeyAndStopWhenUnlisted()
    {
        using var authorityKey = FedKey.Create();
        using var gatewayKey = FedKey.Create();
        var acfg = Config("ml-authority", "authority");
        var aNode = FedNode(acfg, authorityKey, 401);
        var gcfg = Config("ml-gateway", "gateway");
        var gNode = FedNode(gcfg, gatewayKey, 402);
        Assert.Empty(acfg.Friends.Shared.GatewayKeyIds);
        Assert.True(SharedFriends.Valid(acfg));    // no gateway key ids needed with master-list trust
        var authority = await Start(acfg, services: s => s.AddSingleton(aNode));
        gcfg.Friends.Shared.AuthorityUrl = authority.Http.BaseAddress!.ToString();
        gcfg.Friends.Shared.AuthorityServerId = aNode.SelfId;
        Assert.Equal("", gcfg.Friends.Shared.AuthorityKey);
        Assert.True(SharedFriends.Valid(gcfg));    // no authority key needed with master-list trust
        var gateway = await Start(gcfg, services: s => s.AddSingleton(gNode));
        var local = Key(gateway.Keys, "client").Key!;
        Lists(aNode, gNode);
        Lists(gNode, aNode);

        using var cardA = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var path = "/tag/friends/request";
        var sent = await Ok(await Send(gateway, local, path, Sign(cardA, A, path, new { fromPilotId = A, fromName = "Synthetic A", toPilotId = B, source = "web" })));
        Assert.Equal("Sent", sent.GetProperty("result").GetString());
        Assert.DoesNotContain(B.ToString(), gateway.Local.ExportState());   // nothing written to the gateway's local list

        // an unsigned call (no key, no federation signature) is still refused at the authority
        using (var bare = new HttpRequestMessage(HttpMethod.Get, "/tag/friends/" + A))
            Assert.Contains((await authority.Http.SendAsync(bare)).StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });

        // the gateway leaves the authority's master list: its signed calls stop working at once
        aNode.ApplyMasterList(Array.Empty<FederationNode.MasterListEntry>(), complete: true);
        Assert.False(aNode.IsFriendsGateway(gNode.SelfId));
        var after = await Send(gateway, local, path, Sign(cardA, A, path, new { fromPilotId = A, fromName = "Synthetic A", toPilotId = B + 1, source = "web" }));
        Assert.Equal("friends-authority-auth", await Error(after, HttpStatusCode.ServiceUnavailable));
    }

    [Fact]
    public void MasterListFriendsTrustIsOptIn()
    {
        var cfg = Config("ml-off", "authority");
        Assert.False(SharedFriends.Valid(cfg));          // authority without gateway keys and without master-list trust
        cfg.Federation.Enabled = true;
        cfg.Federation.MasterListPeers.Enabled = true;
        Assert.False(SharedFriends.Valid(cfg));          // peering alone doesn't share friends
        cfg.Federation.MasterListPeers.ShareFriends = true;
        Assert.True(SharedFriends.Valid(cfg));
        var g = Config("ml-off-gw", "gateway");
        g.Friends.Shared.AuthorityUrl = "https://authority.example/";
        Assert.False(SharedFriends.Valid(g));            // no key and no master-list trust
        g.Federation.Enabled = true;
        g.Federation.MasterListPeers.Enabled = true;
        g.Federation.MasterListPeers.ShareFriends = true;
        Assert.True(SharedFriends.Valid(g));
        g.Friends.Shared.AuthorityServerId = "not-an-id";
        Assert.False(SharedFriends.Valid(g));
    }
}
