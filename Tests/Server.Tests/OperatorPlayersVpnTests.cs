using System.Text.Json;
using ServerInfinite.Matchmaking;
using System.Text.Json.Nodes;
using ServerInfinite.Operator;
using Xunit;

namespace Server.Tests;

// [2026-12-20 VPN tag] The operator Players page rows carry vpn, locally and from a federated peer.
public class OperatorPlayersVpnTests
{
    [Fact]
    public void Operator_rows_carry_vpn_and_a_peer_answer_round_trips_it()
    {
        var list = new PlayerListStatus(_ => (new Matchmaker.StatusCounts(0, 0, 0, 0), Array.Empty<LiveCabinet>()), new PlayerPresenceStore(), () => 1, () => DateTime.UtcNow, "t", 0);
        var presence = new List<OperatorPresence>
        {
            new(1, "TUNNEL", 0, 0, 0, "", "", "", "wired", "", null, 0, 1, "", Vpn: true),
            new(2, "PLAIN", 0, 0, 0, "", "", "", "wired", "", null, 0, 1, ""),
        };
        var snap = new OperatorPlayerList(list.Get, _ => presence, () => 1).Get();
        Assert.True(Assert.Single(snap.Rows, r => r.Name == "TUNNEL").Vpn);
        Assert.False(Assert.Single(snap.Rows, r => r.Name == "PLAIN").Vpn);

        var answer = new JsonObject
        {
            ["players"] = new JsonArray(
                new JsonObject { ["pilotId"] = 1, ["name"] = "TUNNEL", ["state"] = "idle", ["vpn"] = true },
                new JsonObject { ["pilotId"] = 2, ["name"] = "OLDERPEER", ["state"] = "idle" }),
        };
        var rows = FederatedOperatorPlayers.Parse(JsonNode.Parse(answer.ToJsonString())!.AsObject(), "peer", "Peer");
        Assert.True(Assert.Single(rows, r => r.Name == "TUNNEL").Vpn);
        Assert.False(Assert.Single(rows, r => r.Name == "OLDERPEER").Vpn);
    }

}
