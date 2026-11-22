using ServerInfinite.Matchmaking;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-11-22] "Wired only, no Wi-Fi ever": a Wired only filter that never widens.</summary>
public class StrictWiredTests
{
    private static PlayerConn Me(bool strict) => new(LinkKind.Wired, ConnPref.WiredOnly) { Bars = 5, MinBars = 4, StrictWired = strict };

    [Fact]
    public void Strict_wired_keeps_wired_only_through_every_widen_step()
    {
        for (var level = 0; level <= 3; level++)
        {
            var c = ConnectionFilter.Combine(new[] { Me(true) }, level, 3);
            Assert.Equal(ConnPref.WiredOnly, c.Pref);
            Assert.False(ConnectionFilter.PairAllowed(c, new PlayerConn(LinkKind.Wifi, ConnPref.Anyone)));
            Assert.False(ConnectionFilter.PairAllowed(c, new PlayerConn(LinkKind.Unknown, ConnPref.Anyone)));
            Assert.True(ConnectionFilter.PairAllowed(c, new PlayerConn(LinkKind.Wired, ConnPref.Anyone)));
        }
        // bars still widen (strict is only about the connection type)
        Assert.Equal(0, ConnectionFilter.Combine(new[] { Me(true) }, 3, 3).MinBars);
    }

    [Fact]
    public void Without_strict_wired_only_still_widens_to_anyone()
    {
        Assert.Equal(ConnPref.Anyone, ConnectionFilter.Combine(new[] { Me(false) }, 3, 3).Pref);
        Assert.Equal(ConnPref.WiredOrUnknown, ConnectionFilter.Combine(new[] { Me(false) }, 1, 3).Pref);
    }

    [Fact]
    public void Strict_only_applies_to_wired_only()
    {
        var c = ConnectionFilter.Combine(new[] { new PlayerConn(LinkKind.Wired, ConnPref.WiredOrUnknown) { StrictWired = true } }, 3, 3);
        Assert.Equal(ConnPref.Anyone, c.Pref);
    }

    [Fact]
    public void Federation_carries_strict_wired()
    {
        var back = ServerInfinite.Federation.FederationNode.ConnFrom(ServerInfinite.Federation.FederationNode.ConnTo(Me(true)));
        Assert.True(back.StrictWired);
        Assert.False(ServerInfinite.Federation.FederationNode.ConnFrom(ServerInfinite.Federation.FederationNode.ConnTo(Me(false))).StrictWired);
    }
}
