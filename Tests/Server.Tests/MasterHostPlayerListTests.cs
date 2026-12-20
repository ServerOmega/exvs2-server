using System.Text.Json.Nodes;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using Xunit;

namespace Server.Tests;

/// <summary>[master host player list] Which server lists every federated server's players, and parsing a peer's answer.</summary>
public sealed class MasterHostPlayerListTests
{
    private static CardServerConfig Cfg(string masterUrl, string publicUrl, bool fed = true, bool master = true)
    {
        var c = new CardServerConfig();
        c.Federation.Enabled = fed;
        c.Federation.PublicUrl = publicUrl;
        c.MasterServer.Enabled = master;
        c.MasterServer.Url = masterUrl;
        return c;
    }

    [Fact]
    public void Master_host_is_detected_when_master_and_public_urls_share_a_host()
    {
        Assert.True(MasterHostRole.ShowsAllPlayers(Cfg("https://203.0.113.10", "http://203.0.113.10:28090")));
        Assert.True(MasterHostRole.ShowsAllPlayers(Cfg("http://127.0.0.1:28200", "http://203.0.113.10:28090")));
        Assert.True(MasterHostRole.ShowsAllPlayers(Cfg("https://Master.Example.net/", "http://master.example.net:28090")));
    }

    [Fact]
    public void Other_servers_keep_their_own_list()
    {
        Assert.False(MasterHostRole.ShowsAllPlayers(Cfg("https://203.0.113.10", "http://203.0.113.20:28090")));
        Assert.False(MasterHostRole.ShowsAllPlayers(Cfg("https://203.0.113.10", "http://203.0.113.10:28090", fed: false)));
        Assert.False(MasterHostRole.ShowsAllPlayers(Cfg("https://203.0.113.10", "http://203.0.113.10:28090", master: false)));
    }

    [Fact]
    public void Setting_forces_it_on_or_off()
    {
        var on = Cfg("https://203.0.113.10", "http://203.0.113.20:28090");
        on.MasterServer.ShowAllPlayers = true;
        Assert.True(MasterHostRole.ShowsAllPlayers(on));
        var off = Cfg("https://203.0.113.10", "http://203.0.113.10:28090");
        off.MasterServer.ShowAllPlayers = false;
        Assert.False(MasterHostRole.ShowsAllPlayers(off));
    }

    [Fact]
    public void Peer_rows_are_marked_remote_and_searchable_by_server()
    {
        var body = JsonNode.Parse("""
        {"players":[
          {"pilotId":5001,"name":"Remote Ace","state":"battle","region":"EU","onlineSeconds":120,"ip":"203.0.113.99"},
          {"pilotId":0,"name":"nobody"},
          {"pilotId":5002,"name":"Idle One","state":"weird"}
        ]}
        """)!.AsObject();
        var rows = FederatedOperatorPlayers.Parse(body, "srv1-peer", "Paris");
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.True(r.Remote));
        Assert.All(rows, r => Assert.Equal("", r.Ip)); // a peer's IP addresses are never taken
        Assert.Equal("Paris", rows[0].ServerName);
        Assert.Equal("idle", rows[1].State);
        var snap = new OperatorPlayerList.Snapshot(2, 0, 1, 1, rows, DateTime.UtcNow);
        var (page, total) = OperatorPlayerList.Query(snap, "paris", null, 0, 50);
        Assert.Equal(2, total);
    }
}
