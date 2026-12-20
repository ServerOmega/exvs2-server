using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-12-20 players list P2P ping] Measured pair samples first, else the server-ping sum, per listed player.</summary>
public class PlayerListP2pPingTests
{
    private static PlayerListRow Row(string name, uint pilot, int? rtt) =>
        new(name, "idle", null, "wired", "stable", RttMs: rtt) { PilotId = pilot, ProfileKey = "k" + pilot };

    [Fact]
    public void A_measured_sample_wins_over_the_estimate_and_carries_its_age()
    {
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1);
        mm.NotePeerRtt(100, 101, 42, 90);
        var rows = new[] { Row("ME", 100, 20), Row("PEER", 101, 30), Row("OTHER", 102, 50) };
        var got = PlayerListP2pPing.Build(100, rows, (a, b) => mm.PeerRttSample(a, b, 100), 20);
        Assert.Equal(2, got.Count);
        var peer = got.Single(e => e.Name == "PEER");
        Assert.True(peer.Measured);
        Assert.Equal(42, peer.Ms);
        Assert.Equal(10, peer.AgeSeconds);
        var other = got.Single(e => e.Name == "OTHER");
        Assert.False(other.Measured);
        Assert.Equal(70, other.Ms);
        Assert.Null(other.AgeSeconds);
        Assert.DoesNotContain(got, e => e.Name == "ME");
    }

    [Fact]
    public void An_expired_sample_is_not_used_and_no_server_ping_means_no_entry()
    {
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1);
        mm.NotePeerRtt(100, 101, 42, 0);
        var later = mm.PingAwarePeerTtlSeconds + 1;
        Assert.Null(mm.PeerRttSample(100, 101, later));
        var rows = new[] { Row("PEER", 101, null), Row("NOPILOT", 0, 10) };
        Assert.Empty(PlayerListP2pPing.Build(100, rows, (a, b) => mm.PeerRttSample(a, b, later), 20));
        // the viewer's own ping unknown: no estimate
        Assert.Empty(PlayerListP2pPing.Build(100, new[] { Row("PEER", 101, 30) }, (_, _) => null, null));
        // ...unless the viewer's own row shows it
        var e = Assert.Single(PlayerListP2pPing.Build(100, new[] { Row("ME", 100, 25), Row("PEER", 101, 30) }, (_, _) => null, null));
        Assert.Equal(55, e.Ms);
    }

    [Fact]
    public void Samples_are_symmetric_and_unknown_viewers_get_nothing()
    {
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1);
        mm.NotePeerRtt(101, 100, 33, 5);
        Assert.Equal(33, mm.PeerRttSample(100, 101, 6)!.Value.RttMs);
        Assert.Empty(PlayerListP2pPing.Build(0, new[] { Row("PEER", 101, 30) }, (_, _) => null, 10));
    }
}
