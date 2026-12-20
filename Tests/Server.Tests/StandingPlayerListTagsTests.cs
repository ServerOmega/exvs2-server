using System.Text.Json;
using System.Text.Json.Nodes;
using ServerInfinite.Matchmaking;
using ServerInfinite.Operator;
using Xunit;

namespace Server.Tests;

// [2026-12-20 standing player list tags] presence ipv6 / portStatus -> GET /players and the operator Players page. Fake data only.
public class StandingPlayerListTagsTests
{
    private static PlayerListReply Build(PlayerPresenceStore store) =>
        store.Build(new Matchmaker.StatusCounts(1, 0, 0, 0), Array.Empty<LiveCabinet>(), 5, 90, 200, "t", 5, DateTime.UtcNow);

    private static string Json(object o) => JsonSerializer.Serialize(o, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public void PresenceJsonReadsTheNewFieldsAndOlderClientsLeaveThemUnknown()
    {
        var opts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var newer = JsonSerializer.Deserialize<PresenceReport>("""{"pilotId":1,"name":"Ann","ipv6":false,"portStatus":"closed"}""", opts)!;
        Assert.False(newer.Ipv6);
        Assert.Equal("closed", newer.PortStatus);
        var older = JsonSerializer.Deserialize<PresenceReport>("""{"pilotId":2,"name":"Ben"}""", opts)!;
        Assert.Null(older.Ipv6);
        Assert.Null(older.PortStatus);
    }

    [Theory]
    [InlineData("closed", "closed")]
    [InlineData("CHANGED", "changed")]
    [InlineData("open", null)]
    [InlineData("weird", null)]
    [InlineData(null, null)]
    public void PlayerListShowsOnlyTagWorthyPortWords(string? sent, string? shown)
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1, Name = "Ann", Ipv6 = true, PortStatus = sent }, 5);
        var row = Assert.Single(Build(store).Players);
        Assert.Equal(shown, row.PortStatus);
        Assert.Null(row.Ipv6);   // has IPv6: no tag
    }

    [Fact]
    public void NoIpv6AndClosedPortReachThePlayerList()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1, Name = "Ann", Ipv6 = false, PortStatus = "closed" }, 5);
        var row = Assert.Single(Build(store).Players);
        Assert.False(row.Ipv6);
        Assert.Equal("closed", row.PortStatus);
        var json = Json(row);
        Assert.Contains("\"ipv6\":false", json);
        Assert.Contains("\"portStatus\":\"closed\"", json);
    }

    [Fact]
    public void OlderClientIsNeverTaggedAndJsonStaysAsBefore()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1, Name = "Ann" }, 5);
        var row = Assert.Single(Build(store).Players);
        Assert.Null(row.Ipv6);
        Assert.Null(row.PortStatus);
        var json = Json(row);
        Assert.DoesNotContain("ipv6", json);
        Assert.DoesNotContain("portStatus", json);
    }

    [Fact]
    public void ALaterReportWithoutTheFieldsClearsThem()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1, Name = "Ann", Ipv6 = false, PortStatus = "changed" }, 5);
        Assert.Equal("changed", Build(store).Players[0].PortStatus);
        store.Upsert(new PresenceReport { PilotId = 1, Name = "Ann", Ipv6 = true, PortStatus = "open" }, 6);
        var row = Build(store).Players[0];
        Assert.Null(row.Ipv6);
        Assert.Null(row.PortStatus);
    }

    [Fact]
    public void OperatorListAndFederationCarryTheTags()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1, Name = "Ann", Ipv6 = false, PortStatus = "changed" }, 5);
        store.Upsert(new PresenceReport { PilotId = 2, Name = "Ben" }, 5);
        var snap = store.OperatorSnapshot(5, 90);
        var ann = snap.Single(p => p.Name == "Ann");
        Assert.False(ann.Ipv6);
        Assert.Equal("changed", ann.PortStatus);
        var ben = snap.Single(p => p.Name == "Ben");
        Assert.Null(ben.Ipv6);
        Assert.Null(ben.PortStatus);

        var list = new OperatorPlayerList(() => Build(store), t => store.OperatorSnapshot(t, 90), () => 5).Get();
        var a = list.Rows.Single(r => r.Name == "Ann");
        Assert.False(a.Ipv6);
        Assert.Equal("changed", a.PortStatus);

        // a peer's answer: only known values are taken
        var body = JsonNode.Parse("""
        {"players":[
          {"pilotId":7,"name":"Cy","state":"idle","ipv6":false,"portStatus":"closed"},
          {"pilotId":8,"name":"Di","state":"idle","ipv6":true,"portStatus":"open"},
          {"pilotId":9,"name":"Ed","state":"idle"}
        ]}
        """)!.AsObject();
        var rows = FederatedOperatorPlayers.Parse(body, "peer", "Peer");
        Assert.False(rows.Single(r => r.Name == "Cy").Ipv6);
        Assert.Equal("closed", rows.Single(r => r.Name == "Cy").PortStatus);
        Assert.Null(rows.Single(r => r.Name == "Di").Ipv6);
        Assert.Null(rows.Single(r => r.Name == "Di").PortStatus);
        Assert.Null(rows.Single(r => r.Name == "Ed").Ipv6);
        Assert.Null(rows.Single(r => r.Name == "Ed").PortStatus);
    }
}
