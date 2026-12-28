using System.Text.Json;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-15] Player list filter note: POST /tag/players/filtered tells a viewer which listed players they can't be matched with because
// of those players' connection filters. Fake names and ids only. Probes are off here, so the connection word a Client reports is the one used.
public class PlayerFilterNoteTests
{
    private static (PlayerPresenceStore Presence, ConnectionFilterService Conn, PlayerListStatus List) Rig(bool enabled = true)
    {
        var presence = new PlayerPresenceStore();
        var opts = new ConnectionFilterConfigurations { Enabled = enabled, RequireVerifiedWired = false, Probe = new LinkProbeConfigurations { Enabled = false } };
        var conn = new ConnectionFilterService(presence, opts, clock: () => 1);
        var list = new PlayerListStatus(_ => (new Matchmaker.StatusCounts(0, 0, 0, 0), Array.Empty<LiveCabinet>()), presence, () => 1, () => DateTime.UtcNow, "t", 0);
        return (presence, conn, list);
    }

    private static void In(PlayerPresenceStore p, uint pilot, string name, string connection, string? filter = null, string? region = null, bool same = false) =>
        p.Upsert(new PresenceReport { PilotId = pilot, Name = name, Connection = connection, ConnFilter = filter, Region = region, RegionFilter = same ? "same" : null }, 1);

    private static string[] Names(IReadOnlyList<PlayerFilterNote.Entry>? r) => r!.Select(x => x.Name!).OrderBy(x => x).ToArray();

    [Fact]
    public void A_wifi_viewer_is_turned_away_by_wired_filters_only()
    {
        var (p, conn, list) = Rig();
        In(p, 1, "VIEWER", "wifi");
        In(p, 2, "STRICT", "wired", "wired-only");
        In(p, 3, "EASY", "wired");
        In(p, 4, "WIFIFRIEND", "wifi", "wired-only");
        var r = PlayerFilterNote.Blocked(1, list.Get().Players, conn, (_, _) => null, 1);
        Assert.Equal(new[] { "STRICT", "WIFIFRIEND" }, Names(r));
        // a wired viewer is not turned away by wired-only
        In(p, 1, "VIEWER", "wired");
        Assert.Empty(PlayerFilterNote.Blocked(1, list.Get().Players, conn, (_, _) => null, 1)!);
    }

    [Fact]
    public void A_search_that_has_widened_no_longer_blocks()
    {
        var (p, conn, list) = Rig();
        In(p, 1, "VIEWER", "wifi");
        In(p, 2, "STRICT", "wired", "wired-only");
        Assert.Equal(new[] { "STRICT" }, Names(PlayerFilterNote.Blocked(1, list.Get().Players, conn, (_, _) => null, 1)));
        // the search has gone through both widening steps: the connection filter is dropped
        Assert.Empty(PlayerFilterNote.Blocked(1, list.Get().Players, conn, (pilot, _) => pilot == 2 ? (130.0, 2, 2) : null, 1)!);
    }

    [Fact]
    public void Region_and_bars_count_only_when_known()
    {
        var (p, conn, list) = Rig();
        In(p, 1, "VIEWER", "wired", region: "NA");
        In(p, 2, "HOMEBODY", "wired", region: "EU", same: true);
        In(p, 3, "NOREGION", "wired", region: "NONE", same: true);
        In(p, 4, "OPEN", "wired", region: "EU");
        Assert.Equal(new[] { "HOMEBODY" }, Names(PlayerFilterNote.Blocked(1, list.Get().Players, conn, (_, _) => null, 1)));
        // same region only still blocks after the search has widened
        Assert.Equal(new[] { "HOMEBODY" }, Names(PlayerFilterNote.Blocked(1, list.Get().Players, conn, (pilot, _) => pilot == 2 ? (130.0, 2, 2) : null, 1)));
        // bars: nobody has measured bars here (probes off), so a minimum never blocks
        Assert.False(PlayerFilterNote.Blocks(new PlayerConn(LinkKind.Wired, ConnPref.Anyone) { Bars = 0 }, new PlayerConn(LinkKind.Wired, ConnPref.Anyone) { MinBars = 5 }));
        Assert.True(PlayerFilterNote.Blocks(new PlayerConn(LinkKind.Wired, ConnPref.Anyone) { Bars = 3 }, new PlayerConn(LinkKind.Wired, ConnPref.Anyone) { MinBars = 4 }));
        Assert.False(PlayerFilterNote.Blocks(new PlayerConn(LinkKind.Wired, ConnPref.Anyone) { Bars = 4 }, new PlayerConn(LinkKind.Wired, ConnPref.Anyone) { MinBars = 4 }));
        // a wired claim still being checked is not held against the viewer
        Assert.False(PlayerFilterNote.Blocks(new PlayerConn(LinkKind.Unknown, ConnPref.Anyone), new PlayerConn(LinkKind.Wired, ConnPref.WiredOnly), viewerWiredPending: true));
        Assert.True(PlayerFilterNote.Blocks(new PlayerConn(LinkKind.Unknown, ConnPref.Anyone), new PlayerConn(LinkKind.Wired, ConnPref.WiredOnly)));
    }

    [Fact]
    public void No_answer_when_the_filter_is_off_or_the_viewer_is_not_here()
    {
        var (p, conn, list) = Rig(enabled: false);
        In(p, 1, "VIEWER", "wifi"); In(p, 2, "STRICT", "wired", "wired-only");
        Assert.Null(PlayerFilterNote.Blocked(1, list.Get().Players, conn, (_, _) => null, 1));
        var (p2, conn2, list2) = Rig();
        In(p2, 2, "STRICT", "wired", "wired-only");
        Assert.Null(PlayerFilterNote.Blocked(1, list2.Get().Players, conn2, (_, _) => null, 1));   // viewer has no presence
        Assert.Null(PlayerFilterNote.Blocked(0, list2.Get().Players, conn2, (_, _) => null, 1));
    }

    [Fact]
    public void The_public_list_never_carries_filters_or_ids()
    {
        var (p, conn, list) = Rig();
        In(p, 7001, "VIEWER", "wifi");
        In(p, 7002, "STRICT", "wired", "wired-only", region: "EU", same: true);
        var pub = JsonSerializer.Serialize(list.Get());
        Assert.Contains("STRICT", pub);
        foreach (var bad in new[] { "7001", "7002", "pilot", "wired-only", "filter", "sameRegion", "minBars" }) Assert.DoesNotContain(bad, pub, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(7002u, list.Get().Players.Single(r => r.Name == "STRICT").PilotId);   // kept on the row for the per-viewer answer only
    }
}
