using ServerInfinite.Federation;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-12-08 cross-match links] Which peers a server reports to the master as "cross-matching with me".</summary>
public sealed class CrossMatchLinksPeersTests
{
    private static async Task<(FedWorld W, FedServer A, FedServer B, FedServer C)> Three(bool cShared = true)
    {
        var w = new FedWorld();
        var a = w.Add("la", 101);
        var b = w.Add("fr", 202);
        var c = w.Add("tw", 303, shared: cShared);
        w.Start();
        await w.Pump(3);
        return (w, a, b, c);
    }

    private static string[] Ids(params FedServer[] s) => s.Select(x => x.Key.ServerId).OrderBy(i => i, StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task Peers_that_answer_are_reported_by_federation_id()
    {
        var (_, a, b, c) = await Three();
        Assert.Equal(Ids(b, c), a.Node.LinkedPeerIds());
        Assert.Equal(Ids(a, c), b.Node.LinkedPeerIds());
        Assert.Equal(Ids(a, b), c.Node.LinkedPeerIds());
    }

    [Fact]
    public async Task A_peer_without_shared_queues_is_not_a_cross_match_link_and_reports_none()
    {
        var (_, a, b, c) = await Three(cShared: false);
        Assert.Equal(Ids(b), a.Node.LinkedPeerIds());
        Assert.Empty(c.Node.LinkedPeerIds());
    }

    [Fact]
    public async Task A_disabled_peer_is_not_reported()
    {
        var (_, a, b, c) = await Three();
        a.Node.Peers.Single(p => p.ServerId == b.Key.ServerId).Enabled = false;
        Assert.Equal(Ids(c), a.Node.LinkedPeerIds());
    }

    [Fact]
    public async Task A_peer_that_stopped_answering_drops_out()
    {
        var (w, a, _, _) = await Three();
        Assert.Equal(2, a.Node.LinkedPeerIds().Count);
        w.Offset += 120;
        Assert.Empty(a.Node.LinkedPeerIds());
    }
}
