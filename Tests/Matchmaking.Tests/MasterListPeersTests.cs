using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-12-13 master-list peers] Opt-in auto peering (and shared-friends trust) from trusted master lists.</summary>
public sealed class MasterListPeersTests
{
    /// <summary>A fake master: its public list rows and the descriptors it serves; can fail.</summary>
    private sealed class FakeMaster
    {
        public readonly List<JsonObject> Rows = new();
        public readonly List<JsonNode> Descriptors = new();
        public bool Fail;
        public int Gets;

        public void List(FedServer s, string? host = null, bool verified = true, string? fedId = null)
        {
            Rows.RemoveAll(r => (string?)r["fedId"] == (fedId ?? s.Key.ServerId));
            Rows.Add(new JsonObject
            {
                ["id"] = "srv-" + s.Name, ["fedId"] = fedId ?? s.Key.ServerId, ["name"] = s.Name, ["verified"] = verified,
                ["endpoint"] = $"http://{host ?? s.Name + ".test"}:28080",
            });
            if (s.Node != null) Descriptors.Add(s.Node.Descriptor.DeepClone());
        }

        public void Unlist(FedServer s) => Rows.RemoveAll(r => (string?)r["fedId"] == s.Key.ServerId);

        public Task<string> Get(string url, CancellationToken ct)
        {
            Gets++;
            if (Fail) throw new HttpRequestException("master down (test)");
            if (url.Contains(MasterSigning.DescriptorsPath, StringComparison.Ordinal))
                return Task.FromResult(new JsonObject { ["descriptors"] = new JsonArray(Descriptors.Select(d => d.DeepClone()).ToArray()) }.ToJsonString());
            return Task.FromResult(new JsonObject { ["servers"] = new JsonArray(Rows.Select(r => (JsonNode)r.DeepClone()).ToArray()) }.ToJsonString());
        }
    }

    private static (FedWorld W, List<FedServer> S) World(int n, Action<FederationConfigurations>? tweak = null, bool shareFriends = true)
    {
        var w = new FedWorld();
        var names = new[] { "aa", "bb", "cc", "dd" };
        var list = new List<FedServer>();
        for (var i = 0; i < n; i++)
            list.Add(w.Add(names[i], 101 * (i + 1), tweak: c =>
            {
                c.MasterListPeers = new MasterListPeersConfigurations { Enabled = true, ShareFriends = shareFriends, AllowHttp = true, DropGraceSeconds = 0 };
                tweak?.Invoke(c);
            }));
        // no static peers: nodes are built with only what each config lists
        foreach (var s in list)
        {
            s.Node = new FederationNode(s.Cfg, s.Mm, s.Key, w.Board.For(s.Url), s.Block, "0.8.0-test", "IB-1.13-b106547", w.Now, log: m => { lock (s.Log) s.Log.Add(m); });
            w.Board.Nodes[s.Url] = s.Node;
        }
        return (w, list);
    }

    private static MasterListPeerSync Sync(FedServer s, params FakeMaster[] masters)
    {
        var urls = masters.Select((_, i) => $"https://master{i}.example").ToList();
        return new MasterListPeerSync(s.Node, s.Cfg.MasterListPeers, urls,
            (u, ct) => masters[int.Parse(new Uri(u).Host["master".Length..].Split('.')[0])].Get(u, ct), m => { lock (s.Log) s.Log.Add(m); });
    }

    private static FedPeer? PeerOf(FedServer s, FedServer other) => s.Node.Peers.FirstOrDefault(p => p.ServerId == other.Key.ServerId);

    [Fact]
    public async Task Listed_servers_become_verified_live_peers_and_cross_match_without_a_restart()
    {
        var (w, s) = World(2);
        var m = new FakeMaster();
        m.List(s[0]); m.List(s[1]);
        Assert.Empty(s[0].Node.Peers);
        Assert.True(await Sync(s[0], m).PollAsync(CancellationToken.None));
        Assert.True(await Sync(s[1], m).PollAsync(CancellationToken.None));
        var p = PeerOf(s[0], s[1])!;
        Assert.True(p.Auto);
        Assert.True(p.OnMasterList);
        Assert.NotNull(p.Descriptor);                       // the master's copy verified against the pinned id
        Assert.Equal(s[1].Key.ServerId, p.Descriptor!.ServerId);
        Assert.DoesNotContain(s[0].Node.Peers, x => x.ServerId == s[0].Key.ServerId);   // never itself
        await w.Pump(3);
        Assert.Equal(new[] { s[1].Key.ServerId }, s[0].Node.LinkedPeerIds());   // mutual signed calls work
        Assert.Equal(new[] { s[0].Key.ServerId }, s[1].Node.LinkedPeerIds());
        Assert.Contains(s[0].Log, l => l.Contains("auto peer") && l.Contains("added"));
    }

    [Fact]
    public async Task Master_list_peers_are_trusted_for_shared_friends_with_a_signed_replay_safe_call()
    {
        var (_, s) = World(2);
        var m = new FakeMaster();
        m.List(s[0]); m.List(s[1]);
        await Sync(s[0], m).PollAsync(CancellationToken.None);
        await Sync(s[1], m).PollAsync(CancellationToken.None);
        Assert.True(s[0].Node.IsFriendsGateway(s[1].Key.ServerId));
        Assert.Equal(s[1].Key.ServerId, s[0].Node.MasterListPeerByHost("bb.test"));

        var body = System.Text.Encoding.UTF8.GetBytes("{\"fromPilotId\":1}");
        const string path = "/tag/friends/request?x=1";
        var h = s[1].Node.SignFriendsRequest(s[0].Key.ServerId, "POST", path, body);
        Assert.Equal(s[1].Key.ServerId, s[0].Node.VerifyFriendsGateway("POST", path, h, body, out _));
        Assert.Null(s[0].Node.VerifyFriendsGateway("POST", path, h, body, out var replay));
        Assert.Equal("replay", replay);

        var h2 = s[1].Node.SignFriendsRequest(s[0].Key.ServerId, "POST", path, body);
        Assert.Null(s[0].Node.VerifyFriendsGateway("POST", path, h2, System.Text.Encoding.UTF8.GetBytes("{\"fromPilotId\":2}"), out var tampered));
        Assert.Equal("bad signature", tampered);
        var h3 = s[1].Node.SignFriendsRequest("srv1-someoneelse0000000", "POST", path, body);
        Assert.Null(s[0].Node.VerifyFriendsGateway("POST", path, h3, body, out _));   // signed for another audience

        // an unlisted signer (valid key, not on the list) is not a gateway
        var stranger = FedKey.Create();
        var h4 = new Dictionary<string, string>(h2) { [FedSigning.HeaderServer] = stranger.ServerId };
        Assert.Null(s[0].Node.VerifyFriendsGateway("POST", path, h4, body, out var notPeer));
        Assert.Contains("not a master-list peer", notPeer);
    }

    [Fact]
    public async Task Friends_trust_needs_ShareFriends()
    {
        var (_, s) = World(2, shareFriends: false);
        var m = new FakeMaster();
        m.List(s[0]); m.List(s[1]);
        await Sync(s[0], m).PollAsync(CancellationToken.None);
        Assert.NotNull(PeerOf(s[0], s[1])?.Descriptor);
        Assert.False(s[0].Node.IsFriendsGateway(s[1].Key.ServerId));
    }

    [Fact]
    public async Task A_removed_auto_peers_tickets_are_dropped_at_once_and_old_descriptor_errors_clear()
    {
        var (w, s) = World(2);
        var m = new FakeMaster();
        m.List(s[0]); m.List(s[1]);
        var sync0 = Sync(s[0], m);
        await sync0.PollAsync(CancellationToken.None);
        await Sync(s[1], m).PollAsync(CancellationToken.None);
        PeerOf(s[0], s[1])!.LastError = "descriptor: HttpRequestException";   // from before the peer came up
        PeerOf(s[0], s[1])!.RefetchDescriptor = true;
        w.Enter(s[1], 20, new PlayerConn(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 });
        await w.Pump(3);
        Assert.Null(PeerOf(s[0], s[1])!.LastError);   // the descriptor read worked: the old error is gone
        Assert.True(s[0].Mm.RemoteTicketCount() > 0);
        m.Unlist(s[1]);
        await sync0.PollAsync(CancellationToken.None);
        await sync0.PollAsync(CancellationToken.None);
        Assert.Null(PeerOf(s[0], s[1]));
        Assert.Equal(0, s[0].Mm.RemoteTicketCount());   // no pump: dropped with the peer, not by the TTL
    }

    [Fact]
    public async Task A_known_peer_whose_row_turns_unverified_during_a_restart_is_kept_but_a_new_unverified_row_is_not_added()
    {
        var (_, s) = World(3);
        var m = new FakeMaster();
        m.List(s[1]);
        m.List(s[2], verified: false);
        var sync = Sync(s[0], m);
        await sync.PollAsync(CancellationToken.None);
        Assert.NotNull(PeerOf(s[0], s[1])?.Descriptor);
        Assert.Null(PeerOf(s[0], s[2]));                 // never verified: not added
        m.List(s[1], verified: false);                    // the master's check hit bb's restart
        for (var i = 0; i < 3; i++) await sync.PollAsync(CancellationToken.None);
        Assert.NotNull(PeerOf(s[0], s[1]));               // kept (still listed, key known)
        Assert.True(PeerOf(s[0], s[1])!.OnMasterList);
        m.Unlist(s[1]);
        for (var i = 0; i < 2; i++) await sync.PollAsync(CancellationToken.None);
        Assert.Null(PeerOf(s[0], s[1]));                  // really gone from the list: dropped
    }

    [Fact]
    public async Task A_listed_peer_that_restarts_and_is_gone_from_the_list_for_a_while_is_not_dropped_but_a_real_removal_is()
    {
        var (w, s) = World(2, tweak: c => c.MasterListPeers.DropGraceSeconds = 90);   // the shipped default
        var m = new FakeMaster();
        m.List(s[0]); m.List(s[1]);
        var sync = Sync(s[0], m);
        await sync.PollAsync(CancellationToken.None);
        await Sync(s[1], m).PollAsync(CancellationToken.None);
        Assert.NotNull(PeerOf(s[0], s[1])?.Descriptor);

        // bb restarts: it deregisters (row gone) and is back after its first heartbeat, 40 s and four polls later
        m.Unlist(s[1]);
        for (var i = 0; i < 4; i++) { w.Offset += 10; await sync.PollAsync(CancellationToken.None); }
        Assert.NotNull(PeerOf(s[0], s[1]));                 // 4 good polls missing, but only 30 s: kept
        Assert.True(PeerOf(s[0], s[1])!.OnMasterList);      // friends trust follows OnMasterList: it holds through the restart
        m.List(s[1]);
        await sync.PollAsync(CancellationToken.None);
        Assert.NotNull(PeerOf(s[0], s[1]));
        Assert.Equal(0, PeerOf(s[0], s[1])!.MissedPolls);   // the run of misses starts over

        // really removed: gone past the grace time
        m.Unlist(s[1]);
        await sync.PollAsync(CancellationToken.None);
        w.Offset += 60;
        await sync.PollAsync(CancellationToken.None);
        Assert.NotNull(PeerOf(s[0], s[1]));                 // 60 s, still inside the grace
        w.Offset += 40;
        await sync.PollAsync(CancellationToken.None);
        Assert.Null(PeerOf(s[0], s[1]));                    // 100 s: dropped
    }

    [Fact]
    public async Task A_server_that_leaves_the_list_is_dropped_but_static_peers_stay()
    {
        var (_, s) = World(3, tweak: c => { });
        // cc is also a static peer of aa (Federation.Peers): rebuild aa's node with it configured
        s[0].Cfg.Peers.Add(new FederationPeer { ServerId = s[2].Key.ServerId, Url = s[2].Url, Name = "cc" });
        var w = new FedWorld();
        s[0].Node = new FederationNode(s[0].Cfg, s[0].Mm, s[0].Key, w.Board.For(s[0].Url), s[0].Block, "0.8.0-test", "IB-1.13-b106547", w.Now);
        var m = new FakeMaster();
        m.List(s[1]); m.List(s[2]);
        var sync = Sync(s[0], m);
        await sync.PollAsync(CancellationToken.None);
        Assert.True(PeerOf(s[0], s[1])!.Auto);
        Assert.False(PeerOf(s[0], s[2])!.Auto);
        Assert.True(PeerOf(s[0], s[2])!.OnMasterList);

        m.Unlist(s[1]); m.Unlist(s[2]);
        await sync.PollAsync(CancellationToken.None);   // first miss (DropAfterMissedPolls = 2)
        Assert.NotNull(PeerOf(s[0], s[1]));
        await sync.PollAsync(CancellationToken.None);
        Assert.Null(PeerOf(s[0], s[1]));                // auto peer gone
        var st = PeerOf(s[0], s[2])!;                   // static peer untouched
        Assert.False(st.OnMasterList);
        Assert.True(st.Enabled);
        Assert.Equal(s[2].Url, st.ConfiguredUrl);
        Assert.False(s[0].Node.IsFriendsGateway(s[2].Key.ServerId));   // friends trust follows the list

        m.List(s[1]);
        await sync.PollAsync(CancellationToken.None);   // back on the list: back as a peer
        Assert.NotNull(PeerOf(s[0], s[1])?.Descriptor);
    }

    [Fact]
    public async Task Spoofed_rows_and_forged_descriptors_are_refused()
    {
        var (_, s) = World(3);
        var m = new FakeMaster();
        // bb's id listed on a host bb's own signed descriptor doesn't name
        m.List(s[1], host: "evil.test");
        // a forged descriptor for cc: endpoint changed after signing
        m.List(s[2]);
        m.Descriptors.RemoveAll(d => (string?)d["serverId"] == s[2].Key.ServerId);
        var forged = (JsonObject)s[2].Node.Descriptor.DeepClone();
        forged["endpoint"] = "http://evil.test";
        m.Descriptors.Add(forged);
        // a descriptor signed by another key that claims dd's id... and a row whose fedId doesn't match anyone's key
        var other = FedKey.Create();
        var impostor = FedDescriptor.Build(other, 1, DateTimeOffset.UtcNow, "http://dd.test", "dd", "x", "", 999, new[] { FedCaps2.Sign, FedCaps2.Queues }, true);
        impostor["serverId"] = "srv1-aaaaaaaaaaaaaaaaaaaa";
        m.Rows.Add(new JsonObject { ["id"] = "srv-dd", ["fedId"] = "srv1-aaaaaaaaaaaaaaaaaaaa", ["endpoint"] = "http://dd.test:28080", ["verified"] = true });
        m.Descriptors.Add(impostor);
        // an unverified row and a relayed row are skipped by default
        m.Rows.Add(new JsonObject { ["id"] = "srv-u", ["fedId"] = "srv1-uuuuuuuuuuuuuuuuuuuu", ["endpoint"] = "http://u.test:28080", ["verified"] = false });
        m.Rows.Add(new JsonObject { ["id"] = "srv-r", ["fedId"] = "srv1-rrrrrrrrrrrrrrrrrrrr", ["endpoint"] = "http://r.test:28080", ["verified"] = true, ["relayedBy"] = "peer.example" });

        await Sync(s[0], m).PollAsync(CancellationToken.None);
        Assert.Null(PeerOf(s[0], s[1])!.Descriptor);   // host mismatch: never used
        Assert.Null(PeerOf(s[0], s[2])!.Descriptor);   // bad signature
        Assert.Null(s[0].Node.Peers.Single(p => p.ServerId == "srv1-aaaaaaaaaaaaaaaaaaaa").Descriptor);   // id is not the hash of that key
        Assert.DoesNotContain(s[0].Node.Peers, p => p.ServerId is "srv1-uuuuuuuuuuuuuuuuuuuu" or "srv1-rrrrrrrrrrrrrrrrrrrr");
        Assert.False(s[0].Node.IsFriendsGateway(s[1].Key.ServerId));
        Assert.False(s[0].Node.IsFriendsGateway(s[2].Key.ServerId));
        // bb's real endpoint, fetched directly, still fails the host pin
        await s[0].Node.TickAsync(CancellationToken.None);
        Assert.Null(PeerOf(s[0], s[1])!.Descriptor);
    }

    [Fact]
    public async Task Two_rows_claiming_one_federation_id_are_both_ignored()
    {
        var (_, s) = World(2);
        var m = new FakeMaster();
        m.List(s[1]);
        m.Rows.Add(new JsonObject { ["id"] = "srv-copy", ["fedId"] = s[1].Key.ServerId, ["endpoint"] = "http://bb.test:28080", ["verified"] = true });
        await Sync(s[0], m).PollAsync(CancellationToken.None);
        Assert.Null(PeerOf(s[0], s[1]));
    }

    [Fact]
    public async Task A_failed_poll_keeps_the_last_known_peers()
    {
        var (_, s) = World(2);
        var m = new FakeMaster();
        m.List(s[1]);
        var sync = Sync(s[0], m);
        Assert.True(await sync.PollAsync(CancellationToken.None));
        m.Fail = true;
        for (var i = 0; i < 5; i++) Assert.False(await sync.PollAsync(CancellationToken.None));
        Assert.NotNull(PeerOf(s[0], s[1])?.Descriptor);
        Assert.True(PeerOf(s[0], s[1])!.OnMasterList);
        Assert.Single(s[0].Log, l => l.Contains("master list poll failed"));   // logged once, not per poll
        m.Fail = false;
        Assert.True(await sync.PollAsync(CancellationToken.None));
        Assert.Contains(s[0].Log, l => l.Contains("works again"));
    }

    [Fact]
    public async Task One_master_down_never_drops_peers_another_master_does_not_list()
    {
        var (_, s) = World(3, tweak: c => c.MasterListPeers.DropAfterMissedPolls = 1);
        var m0 = new FakeMaster(); var m1 = new FakeMaster();
        m0.List(s[1]); m1.List(s[2]);
        var sync = Sync(s[0], m0, m1);
        await sync.PollAsync(CancellationToken.None);
        Assert.NotNull(PeerOf(s[0], s[1])); Assert.NotNull(PeerOf(s[0], s[2]));
        m1.Fail = true;
        await sync.PollAsync(CancellationToken.None);
        Assert.NotNull(PeerOf(s[0], s[2]));   // only on the master that failed: kept
    }

    [Fact]
    public async Task Excluded_ids_and_the_peer_cap_are_honored_and_auto_peers_survive_a_restart()
    {
        var (w, s) = World(4, tweak: c => { c.MasterListPeers.MaxPeers = 2; });
        s[0].Cfg.MasterListPeers.ExcludeServerIds.Add("srv-cc");
        var m = new FakeMaster();
        m.List(s[1]); m.List(s[2]); m.List(s[3]);
        await Sync(s[0], m).PollAsync(CancellationToken.None);
        Assert.NotNull(PeerOf(s[0], s[1]));
        Assert.Null(PeerOf(s[0], s[2]));      // excluded by its master-list id
        Assert.NotNull(PeerOf(s[0], s[3]));
        var cache = s[0].Node.PeerCache();

        var fresh = new FederationNode(s[0].Cfg, s[0].Mm, s[0].Key, w.Board.For(s[0].Url), s[0].Block, "0.8.0-test", "IB-1.13-b106547", w.Now);
        Assert.Empty(fresh.Peers);
        fresh.LoadPeerCache(JsonNode.Parse(cache.ToJsonString()));
        Assert.Equal(2, fresh.Peers.Count(p => p.Auto && p.Descriptor != null));
    }

    [Theory]
    [InlineData("https://master.example", false, "https://master.example")]
    [InlineData("https://master.example/", false, "https://master.example")]
    [InlineData("http://master.example", false, null)]
    [InlineData("http://master.example", true, "http://master.example")]
    [InlineData("https://user:pw@master.example", false, null)]
    [InlineData("https://master.example/?x=1", false, null)]
    [InlineData("ftp://master.example", true, null)]
    [InlineData("not a url", true, null)]
    public void Master_urls_must_be_https_unless_allowed(string url, bool allowHttp, string? expected) =>
        Assert.Equal(expected, MasterListPeerSync.ValidUrl(url, allowHttp));

    [Fact]
    public async Task Off_by_default_nothing_is_added()
    {
        Assert.False(new FederationConfigurations().MasterListPeers.Enabled);
        Assert.False(new FederationConfigurations().MasterListPeers.ShareFriends);
        Assert.Empty(new FederationConfigurations().MasterListPeers.Urls);
        var (_, s) = World(2, tweak: c => c.MasterListPeers.Enabled = false);
        var m = new FakeMaster();
        m.List(s[1]);
        // the sync is never created when off (Program.cs); a cache with auto peers is ignored too
        s[0].Node.LoadPeerCache(JsonNode.Parse("{\"autoPeers\":[{\"serverId\":\"" + s[1].Key.ServerId + "\"}]}"));
        Assert.Empty(s[0].Node.Peers);
        await Task.CompletedTask;
    }
}
