using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Mvc;
using nue.protocol.mms;
using ServerInfinite.Controllers;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

// [exvs2-lobbies 2026-11-20 quality] Presence reply: widening policy, minimum bars, search state; /players bars.
public class QualityFilterServerTests
{
    private static JsonElement Json(IActionResult r) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static double Now() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    [Fact]
    public void DefaultsAreSensibleAndBarsFilterIsOff()
    {
        var o = new ConnectionFilterConfigurations();
        Assert.False(o.Enabled);
        Assert.Null(o.WidenSteps);
        Assert.Equal(new double[] { 60, 120 }, o.Steps());
        Assert.Empty(new ConnectionFilterConfigurations { WidenSteps = new double[] { 0 } }.Steps());
        Assert.True(o.AllowNeverWiden);
        Assert.False(o.Bars.FilterEnabled);
        Assert.True(o.Bars.ShowOnPlayerList);
        Assert.Equal(0, o.MaxPairRttMs);
        Assert.Equal((40, 80, 130, 200), (o.Bars.Rtt5Ms, o.Bars.Rtt4Ms, o.Bars.Rtt3Ms, o.Bars.Rtt2Ms));
    }

    [Fact]
    public void ServerJsonBindsTheNewKeys()
    {
        var cfg = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionFilter:Enabled"] = "true",
            ["ConnectionFilter:WidenSteps:0"] = "45",
            ["ConnectionFilter:WidenSteps:1"] = "90",
            ["ConnectionFilter:WidenSteps:2"] = "150",
            ["ConnectionFilter:AllowNeverWiden"] = "false",
            ["ConnectionFilter:MaxPairRttMs"] = "220",
            ["ConnectionFilter:Bars:FilterEnabled"] = "true",
            ["ConnectionFilter:Bars:Rtt5Ms"] = "30",
        }).Build();
        var c = new CardServerConfig();
        Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(cfg, c);
        Assert.Equal(new double[] { 45, 90, 150 }, c.ConnectionFilter.WidenSteps);
        Assert.False(c.ConnectionFilter.AllowNeverWiden);
        Assert.Equal(220, c.ConnectionFilter.MaxPairRttMs);
        Assert.True(c.ConnectionFilter.Bars.FilterEnabled);
        Assert.Equal(30, c.ConnectionFilter.Bars.Rtt5Ms);
    }

    [Fact]
    public void ReplyCarriesPolicyBarsAndSearchStateButNoRawDataOfOthers()
    {
        var store = new PlayerPresenceStore();
        var opts = new ConnectionFilterConfigurations { Enabled = true, Bars = { FilterEnabled = true } };
        var svc = new ConnectionFilterService(store, opts);
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, ConnFilterEnabled = true, ConnFilterWidenSteps = opts.Steps(), ConnectionOf = p => svc.Lookup(p),
        };
        var c = new PresenceController(store, svc, mm);
        var j = Json(c.Post(new PresenceReport { PilotId = 9, Connection = "wired", ConnFilter = "wired-only", MinBars = 4, NoWiden = true }));
        var cf = j.GetProperty("connFilter");
        Assert.True(cf.GetProperty("enabled").GetBoolean());
        Assert.True(cf.GetProperty("bars").GetBoolean());
        Assert.True(cf.GetProperty("allowNeverWiden").GetBoolean());
        Assert.Equal(new[] { 60.0, 120.0 }, cf.GetProperty("widenSteps").EnumerateArray().Select(x => x.GetDouble()));
        var conn = j.GetProperty("connection");
        Assert.Equal(4, conn.GetProperty("minBars").GetInt32());
        Assert.True(conn.GetProperty("noWiden").GetBoolean());
        Assert.Equal(0, conn.GetProperty("bars").GetInt32());              // no probes yet
        Assert.Equal(JsonValueKind.Null, j.GetProperty("search").ValueKind);   // not searching

        // now searching (the matchmaker uses the same monotonic clock as presence)
        var e = new Request.EntryMatching
        {
            ApplyId = 1, MatchingTimeout = 600,
            Myclient = new Client { NodeId = 5, PcbSerial = "P5", LocId = "L5", PrefCode = 13 },
            Myplayer = new Player { BanapassportAmId = 9 },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = 20 }
        };
        e.Myclient.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        mm.Entry(e, Now() - 70);
        var s = Json(c.Post(new PresenceReport { PilotId = 9, Connection = "wired", MinBars = 4 })).GetProperty("search");
        Assert.InRange(s.GetProperty("waitedSeconds").GetDouble(), 69, 75);
        Assert.Equal(1, s.GetProperty("level").GetInt32());
        Assert.Equal(2, s.GetProperty("steps").GetInt32());
        Assert.Equal(120, s.GetProperty("nextStepSeconds").GetDouble());
    }

    [Fact]
    public void OldClientWithoutNewFieldsStillWorks()
    {
        var store = new PlayerPresenceStore();
        var svc = new ConnectionFilterService(store, new ConnectionFilterConfigurations { Enabled = true, Bars = { FilterEnabled = true } });
        var j = Json(new PresenceController(store, svc).Post(new PresenceReport { PilotId = 3, Connection = "wired", ConnFilter = "wired-only" }));
        Assert.Equal(0, j.GetProperty("connection").GetProperty("minBars").GetInt32());
        Assert.False(j.GetProperty("connection").GetProperty("noWiden").GetBoolean());
        var l = svc.Lookup(3);
        Assert.Equal(ConnPref.WiredOnly, l.Pref);
        Assert.Equal(0, l.MinBars);
    }
}
