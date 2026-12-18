using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Controllers;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-12-18 cross-server friend id] GET /tag/profile/{key} carries the Friend ID (pilotId) for a profile kept on a
/// federation peer when that peer sends it, and leaves it out when the peer is older and sends none.</summary>
public sealed class PeerProfileFriendIdTests
{
    private const string Key = "00112233445566778899aabbccddeeff";
    private const uint PeerPilot = 202_000_009;

    private sealed class Switchboard : IFedTransport
    {
        public readonly Dictionary<string, FederationNode> ByUrl = new();
        public async Task<FedHttpResult> SendAsync(string baseUrl, string method, string path, IReadOnlyDictionary<string, string> headers, byte[] body, int timeoutMs, CancellationToken ct) =>
            ByUrl.TryGetValue(baseUrl.TrimEnd('/'), out var n) ? await n.HandleAsync(method, path, headers, body, ct) : FedHttpResult.Of(404, new JsonObject { ["error"] = "no host" });
    }

    private static FederationNode Node(Switchboard sw, FedKey key, int block)
    {
        var cfg = new FederationConfigurations
        {
            Enabled = true, SharedQueues = true, AllowHttpPeers = true, PublicUrl = "http://127.0.0.1:" + (29000 + block),
            MasterListPeers = new MasterListPeersConfigurations { Enabled = true, DropAfterMissedPolls = 1, DropGraceSeconds = 0, AllowHttp = true },
        };
        var node = new FederationNode(cfg, new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: block), key, sw, block, "0.8.0-test", "IB-1.13-b106547");
        sw.ByUrl[cfg.PublicUrl] = node;
        return node;
    }

    private static ProfileSummaryIn Sample() => new() { Key = Key, Level = 42, Title = "Rookie" };

    private static JsonElement Json(IActionResult r) =>
        JsonSerializer.SerializeToElement(((ObjectResult)r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    /// <summary>here = the viewer's server (no local profiles), peer = the profile owner's server.</summary>
    private static async Task<(ProfileController Here, PlayerProfileStore PeerStore, FederationNode Peer)> Pair(bool peerSendsPilot)
    {
        var sw = new Switchboard();
        var here = Node(sw, FedKey.Create(), 2001);
        var peer = Node(sw, FedKey.Create(), 2002);
        here.ApplyMasterList(new[] { new FederationNode.MasterListEntry(peer.SelfId, "peer", "http://127.0.0.1:" + (29000 + 2002), null) }, complete: true);
        peer.ApplyMasterList(new[] { new FederationNode.MasterListEntry(here.SelfId, "here", "http://127.0.0.1:" + (29000 + 2001), null) }, complete: true);
        here.OfferDescriptor(peer.Descriptor.DeepClone(), "test");
        peer.OfferDescriptor(here.Descriptor.DeepClone(), "test");
        for (var i = 0; i < 3; i++) { await here.TickAsync(CancellationToken.None); await peer.TickAsync(CancellationToken.None); }

        var peerStore = new PlayerProfileStore();
        peerStore.Apply(PeerPilot, false, true, Sample(), 1);
        peer.LocalProfile = k => peerStore.Get(k, 1);
        if (peerSendsPilot) peer.LocalProfilePilot = k => peerStore.PilotOf(k, 1);
        here.LocalProfile = _ => null;

        var ctl = new ProfileController(new PlayerProfileStore(), here) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        return (ctl, peerStore, peer);
    }

    [Fact]
    public async Task Peer_profile_carries_the_friend_id_when_the_peer_sends_it()
    {
        var (ctl, _, _) = await Pair(peerSendsPilot: true);
        var j = Json(Assert.IsType<OkObjectResult>(await ctl.Get(Key, CancellationToken.None)));
        Assert.Equal("peer", j.GetProperty("home").GetString());
        Assert.Equal(42, j.GetProperty("profile").GetProperty("level").GetInt32());
        Assert.Equal(PeerPilot, j.GetProperty("pilotId").GetUInt32());
        Assert.False(j.GetProperty("profile").TryGetProperty("pilotId", out _));
    }

    [Fact]
    public async Task Peer_profile_from_an_older_peer_without_a_friend_id_leaves_it_out()
    {
        var (ctl, _, _) = await Pair(peerSendsPilot: false);
        var j = Json(Assert.IsType<OkObjectResult>(await ctl.Get(Key, CancellationToken.None)));
        Assert.Equal("peer", j.GetProperty("home").GetString());
        Assert.Equal(42, j.GetProperty("profile").GetProperty("level").GetInt32());
        Assert.False(j.TryGetProperty("pilotId", out _));
    }

    [Fact]
    public async Task Unknown_key_on_every_server_is_still_not_found()
    {
        var (ctl, _, _) = await Pair(peerSendsPilot: true);
        Assert.IsType<NotFoundObjectResult>(await ctl.Get("ff112233445566778899aabbccddeeff", CancellationToken.None));
    }
}
