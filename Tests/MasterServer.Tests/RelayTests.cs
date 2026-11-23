// [2026-11-23 fed-release] Masters serve each other's servers (lab S1: a Client on M2/M3 saw no A/B while M1 was down).
using System.Net;
using System.Text;
using System.Text.Json;
using Exvs2.Master;
using Exvs2.Master.Protocol;
using Exvs2.Master.Registry;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MasterServer.Tests;

public sealed class RelayTests : IDisposable
{
    private readonly FakeClock _clock = new() { UtcNow = DateTime.UtcNow };
    private readonly MasterOptions _o = new() { AllowPrivateEndpoints = false, StaleAfterSeconds = 95, ForgetAfterSeconds = 900, MaxServers = 50, GossipPeers = { "http://m1.example.net:8090" } };
    private readonly List<FedKey> _keys = new();

    public void Dispose() { foreach (var k in _keys) k.Dispose(); }

    private sealed class Mon : IOptionsMonitor<MasterOptions>
    {
        public MasterOptions CurrentValue { get; init; } = new();
        public MasterOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<MasterOptions, string?> listener) => null;
    }

    private ServerRegistry Reg() => new(() => _o, _clock);
    private DescriptorStore Ds() => new(_clock, () => 100);

    /// <summary>A server's own signed descriptor for this endpoint.</summary>
    private System.Text.Json.Nodes.JsonObject Desc(string ep, string name)
    {
        var k = FedKey.Create();
        _keys.Add(k);
        return FedDescriptor.Build(k, 1, new DateTimeOffset(_clock.UtcNow), ep, name, "0.9.0", "IB-1.13", 101, new[] { FedCaps2.Sign }, true);
    }

    private ServerListEntry Row(string ep, string name, int online = 3, DateTime? seen = null) => new()
    {
        Id = "m1-key-" + name, Name = name, Endpoint = ep, MatchUrl = ep + "/match", Online = online, Region = "US-West",
        LastSeen = seen ?? _clock.UtcNow, FirstSeen = _clock.UtcNow.AddHours(-1), Version = "evil", GameVersion = "IB-1.13",
    };

    [Fact]
    public void PeerRows_AreListed_OnlyWithAMatchingSignedDescriptor_NameFromTheDescriptor_OwnRowsWin()
    {
        var r = Reg();
        var ds = Ds();
        Assert.Equal("stored", ds.Offer(Desc("http://a.example.net:28080", "A"), "test"));
        Assert.Equal("stored", ds.Offer(Desc("http://b.example.net:28080", "B"), "test"));
        r.Upsert("own-b", "B here", new HeartbeatRequest { Name = "B (own)", Endpoint = "http://b.example.net:28080" }, "203.0.113.9");
        var n = r.OfferRelayed(new[]
        {
            Row("http://a.example.net:28080", "renamed by the peer"),
            Row("http://b.example.net:28080", "B"),
            Row("http://nobody-signed.example.net:28080", "X"),   // no descriptor names it: not taken
        }, "m1.example.net:8090", ds);
        Assert.Equal(2, n);
        var rows = r.Query(new ListFilter(), _ => true);
        Assert.Equal(2, rows.Count);
        var a = Assert.Single(rows, x => x.Endpoint == "http://a.example.net:28080");
        Assert.Equal("A", a.Name);                       // the server's own signed name, not the peer's
        Assert.Equal("0.9.0", a.Version);
        Assert.Equal(3, a.Online);
        Assert.Equal("m1.example.net:8090", a.RelayedBy);
        Assert.StartsWith("srv1-", a.Id);
        var b = Assert.Single(rows, x => x.Endpoint == "http://b.example.net:28080");
        Assert.Equal("B (own)", b.Name);                 // registered here: ours wins
        Assert.Null(b.RelayedBy);
        Assert.DoesNotContain("relayedBy", JsonSerializer.Serialize(b));
        Assert.NotNull(r.FindRelayed(a.Id));
        // switched off
        _o.RelayPeerLists = false;
        Assert.Single(r.Query(new ListFilter(), _ => true));
        Assert.Null(r.FindRelayed(a.Id));
    }

    [Fact]
    public void RelayedRow_OutlivesItsMasterGoingDown_WhileThisMastersOwnCheckSucceeds_ButNotTheServer()
    {
        var r = Reg();
        var ds = Ds();
        ds.Offer(Desc("http://a.example.net:28080", "A"), "test");
        r.OfferRelayed(new[] { Row("http://a.example.net:28080", "A") }, "m1", ds);
        Assert.Single(r.Query(new ListFilter(), _ => true));
        var due = Assert.Single(r.RelayedDue());
        // M1 goes down (no more pulls); this master checks A itself
        _clock.Advance(60);
        r.MarkRelayedVerified(due.Id, due.Endpoint, ok: true, null);
        _clock.Advance(60);   // 120 s since the last pull: alive only by our own check (60 s ago)
        Assert.Single(r.Query(new ListFilter(), _ => true));
        r.MarkRelayedVerified(due.Id, due.Endpoint, ok: false, "unreachable");   // A itself goes down
        _clock.Advance(60);
        Assert.Empty(r.Query(new ListFilter(), _ => true));
        // without any own check, a row the peer stopped sending goes stale like our own rows
        var ds2 = Ds();
        var r2 = Reg();
        ds2.Offer(Desc("http://c.example.net:28080", "C"), "test");
        r2.OfferRelayed(new[] { Row("http://c.example.net:28080", "C") }, "m1", ds2);
        _clock.Advance(96);
        Assert.Empty(r2.Query(new ListFilter(), _ => true));
        // and a peer can't keep a long-dead server alive by re-sending its old row
        r2.OfferRelayed(new[] { Row("http://c.example.net:28080", "C", seen: _clock.UtcNow.AddSeconds(-500)) }, "m1", ds2);
        Assert.Empty(r2.Query(new ListFilter(), _ => true));
    }

    private sealed class FakePeer : HttpMessageHandler
    {
        public string Descriptors = "{}", List = "{}";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var body = req.RequestUri!.AbsolutePath == MasterSigning.DescriptorsPath ? Descriptors : req.RequestUri.AbsolutePath == MasterSigning.ListPath ? List : "{}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task Gossip_PullsThePeersDescriptorsThenItsList()
    {
        var r = Reg();
        var ds = Ds();
        var d = Desc("http://a.example.net:28080", "A");
        var peer = new FakePeer
        {
            Descriptors = new System.Text.Json.Nodes.JsonObject { ["descriptors"] = new System.Text.Json.Nodes.JsonArray(d) }.ToJsonString(),
            List = JsonSerializer.Serialize(new ServerListReply { Count = 1, Servers = { Row("http://a.example.net:28080", "A", online: 7) } }),
        };
        var g = new GossipService(ds, new Mon { CurrentValue = _o }, NullLogger<GossipService>.Instance, r, peer);
        await g.RoundAsync(CancellationToken.None);
        Assert.Equal(1, g.Stored);
        Assert.Equal(1, g.Relayed);
        var row = Assert.Single(r.Query(new ListFilter(), _ => true));
        Assert.Equal(7, row.Online);
        Assert.Equal("m1.example.net:8090", row.RelayedBy);
    }
}
