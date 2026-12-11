using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Controllers;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

// [2026-12-10 bars] Bars are measured for the player list even while the connection filter is off; /players says so.
public class BarsMeasuredServerTests
{
    private static JsonElement Json(IActionResult r) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static double Now() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    [Fact]
    public void ProbesRunForBarsAloneWhenTheFilterIsOff()
    {
        var o = new ConnectionFilterConfigurations();
        Assert.False(o.Enabled);
        Assert.True(o.Probe.Enabled);
        Assert.True(o.Bars.ShowOnPlayerList);
        var s = new ConnectionFilterService(new PlayerPresenceStore(), o);
        Assert.False(s.ProbesOn);          // filtering still sees no probes
        Assert.True(s.ProbesRunning);      // but the probes run for bars
        Assert.True(s.BarsMeasured);
        Assert.True(s.BarsOnly);
    }

    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, true, true)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    public void BarsMeasuredFollowsProbesAndShowOnPlayerList(bool filter, bool probe, bool show, bool want)
    {
        var o = new ConnectionFilterConfigurations { Enabled = filter, Probe = { Enabled = probe }, Bars = { ShowOnPlayerList = show } };
        Assert.Equal(want, new ConnectionFilterService(new PlayerPresenceStore(), o).BarsMeasured);
    }

    [Fact]
    public void FilteringInputsAreUnchangedWhenOnlyBarsAreMeasured()
    {
        var store = new PlayerPresenceStore();
        var s = new ConnectionFilterService(store, new ConnectionFilterConfigurations { Enabled = false });
        var c = new PresenceController(store, s);
        Json(c.Post(new PresenceReport { PilotId = 5, Connection = "wired", ConnFilter = "wired-only", MinBars = 4 }));
        var l = s.Lookup(5);
        Assert.Equal(0, l.Bars);
        Assert.Null(l.RttMs);
        Assert.Equal(0, l.MinBars);
    }

    [Fact]
    public void PresenceReplyHandsOutAProbeButKeepsTheFilterOff()
    {
        var store = new PlayerPresenceStore();
        var s = new ConnectionFilterService(store, new ConnectionFilterConfigurations { Enabled = false });
        var j = Json(new PresenceController(store, s).Post(new PresenceReport { PilotId = 7, Connection = "wired" }));
        Assert.False(j.GetProperty("connFilter").GetProperty("enabled").GetBoolean());
        Assert.True(j.GetProperty("barsMeasured").GetBoolean());
        var session = j.GetProperty("probe").GetProperty("session").GetString();
        Assert.Equal(32, session!.Length);
        Assert.Equal(0, j.GetProperty("connection").GetProperty("bars").GetInt32());
        // the same session comes back on the next report
        var j2 = Json(new PresenceController(store, s).Post(new PresenceReport { PilotId = 7, Connection = "wired", ProbeSession = session }));
        Assert.Equal(session, j2.GetProperty("probe").GetProperty("session").GetString());
    }

    [Fact]
    public void PresenceReplyIsUnchangedWhenBarsAreNotShown()
    {
        var store = new PlayerPresenceStore();
        var s = new ConnectionFilterService(store, new ConnectionFilterConfigurations { Enabled = false, Bars = { ShowOnPlayerList = false } });
        var j = Json(new PresenceController(store, s).Post(new PresenceReport { PilotId = 8, Connection = "wired" }));
        Assert.False(j.GetProperty("connFilter").GetProperty("enabled").GetBoolean());
        Assert.False(j.TryGetProperty("probe", out _));
        Assert.False(j.TryGetProperty("barsMeasured", out _));
    }

    [Fact]
    public void PlayerListSaysWhetherBarsAreMeasured()
    {
        var store = new PlayerPresenceStore();
        var off = new ConnectionFilterService(store, new ConnectionFilterConfigurations { Enabled = false });
        store.BarsMeasured = () => off.BarsMeasured;
        var list = new PlayerListStatus(_ => (default, Array.Empty<LiveCabinet>()), store, Now);
        var on = JsonSerializer.SerializeToElement(list.Get(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.True(on.GetProperty("barsMeasured").GetBoolean());

        var none = new PlayerPresenceStore();
        var plain = JsonSerializer.SerializeToElement(new PlayerListStatus(_ => (default, Array.Empty<LiveCabinet>()), none, Now).Get(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.False(plain.TryGetProperty("barsMeasured", out _));   // not wired: omitted, like an older server
    }
}
