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
    public void Never_widen_freezes_bars_but_not_the_connection_type_and_same_region_stays_on()
    {
        // [2026-11-22 batch] "Wired first" + never widen. [2026-12-22] same region stays on without never widen.
        var me = Me(false) with { NoWiden = true, Region = "NA", SameRegion = true };
        var one = ConnectionFilter.Combine(new[] { me }, 1, 3);
        Assert.Equal(ConnPref.WiredOrUnknown, one.Pref);
        Assert.Equal(4, one.MinBars);
        Assert.True(one.SameRegion);
        var last = ConnectionFilter.Combine(new[] { me }, 3, 3);
        Assert.Equal(ConnPref.Anyone, last.Pref);
        Assert.True(ConnectionFilter.PairAllowed(last, new PlayerConn(LinkKind.Wifi, ConnPref.Anyone)));
        Assert.Equal(4, last.MinBars);
        Assert.True(last.SameRegion);
        Assert.True(ConnectionFilter.Combine(new[] { me with { NoWiden = false } }, 3, 3).SameRegion);
        // "no Wi-Fi ever" + never widen: everything stays
        var strict = ConnectionFilter.Combine(new[] { me with { StrictWired = true } }, 3, 3);
        Assert.Equal(ConnPref.WiredOnly, strict.Pref);
        Assert.Equal(4, strict.MinBars);
        // a team widens together: the never-widen member's type still loosens with the team
        var team = ConnectionFilter.Combine(new[] { me, new PlayerConn(LinkKind.Wired, ConnPref.Anyone) { Bars = 5 } }, 2, 3);
        Assert.Equal(ConnPref.Anyone, team.Pref);
        Assert.Equal(4, team.MinBars);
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
