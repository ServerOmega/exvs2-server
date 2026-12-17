using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using nue.protocol.mms;
using ServerInfinite.Controllers.UI;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Response;
using Xunit;

namespace Server.Tests;

/// <summary>The operator ban page lists every player online and can ban that pilot id.</summary>
public class OnlinePlayersBanListTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("online-ban-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static (PlayerListStatus Status, PlayerPresenceStore Presence) Players(double now, IReadOnlyList<LiveCabinet> live, Action<PlayerPresenceStore> fill)
    {
        var presence = new PlayerPresenceStore();
        fill(presence);
        var status = new PlayerListStatus(
            _ => (new Matchmaker.StatusCounts(live.Count + presence.Count, live.Count(c => c.State == "searching"), live.Count(c => c.State == "inMatch"), 2), live),
            presence, () => now, () => new DateTime(2026, 12, 17, 3, 0, 0, DateTimeKind.Utc),
            "test", cacheSeconds: 0);
        return (status, presence);
    }

    [Fact]
    public void Lists_Every_Online_Player_With_Name_Pilot_Server_And_Status()
    {
        const double now = 1_000_000;
        var live = new List<LiveCabinet>
        {
            new(1002, "searching", "Fes", 1),
            new(1003, "inMatch", "Arcade", 2),
        };
        var (status, _) = Players(now, live, presence =>
        {
            presence.Upsert(new PresenceReport { PilotId = 1001, Name = "Ace Pilot", Activity = "menu" }, now);
            presence.Upsert(new PresenceReport { PilotId = 1002, Name = "Room Host" }, now);
            presence.Upsert(new PresenceReport { PilotId = 1003, Name = "In Match" }, now);
        });

        var rows = OnlinePlayerList.From(status.Get(), "West Server");

        Assert.Equal(3, rows.Count);
        var ace = Assert.Single(rows, r => r.PilotId == 1001);
        Assert.Equal("Ace Pilot", ace.Name);
        Assert.Equal("West Server", ace.Place);
        Assert.Equal("In the menu", ace.Status);

        var host = Assert.Single(rows, r => r.PilotId == 1002);
        Assert.Equal("Room Host", host.Name);
        Assert.Equal("West Server", host.Place);
        Assert.Equal("Searching · Fes", host.Status);

        var guest = Assert.Single(rows, r => r.PilotId == 1003);
        Assert.Equal("In Match", guest.Name);
        Assert.Equal("In a match · Arcade", guest.Status);
    }

    [Fact]
    public void Room_Home_Server_Is_The_Place()
    {
        var row = new PlayerListRow("Ace", "inMatch", "Fes", "wired", "stable")
        {
            PilotId = 55,
            Room = new PlayerRoomRow(PlayerRoomRow.Public, 9, "Friday", Home: "East Server"),
        };
        var reply = new PlayerListReply("exvs2-matchmaking", "t", 1, 0, 1, 0, DateTime.UtcNow, 0, new[] { row });
        var listed = OnlinePlayerList.From(reply, "West Server");
        Assert.Equal("East Server", listed[0].Place);
        Assert.Equal(55u, listed[0].PilotId);
    }

    [Fact]
    public void Public_Player_Json_Carries_The_Pilot_Id_As_Friend_Id()
    {
        // [2026-12-17 friend id] the Friend ID is sent so the Client's profile viewer can show it and offer Add friend
        var row = new PlayerListRow("Ace", "idle", null, "unknown", "unknown") { PilotId = 424242 };
        var json = JsonSerializer.Serialize(row);
        Assert.Equal(424242u, JsonDocument.Parse(json).RootElement.GetProperty("pilotId").GetUInt32());
        var unknown = JsonSerializer.Serialize(new PlayerListRow("Ace", "idle", null, "unknown", "unknown"));
        Assert.DoesNotContain("pilotId", unknown, StringComparison.OrdinalIgnoreCase);   // left out when not known
    }

    [Fact]
    public void Search_Matches_Name_Pilot_Place_Or_Status()
    {
        var player = new OnlinePlayerDto { Name = "Ace Pilot", PilotId = 1001, Place = "West Server", Status = "Searching" };
        Assert.True(OnlinePlayerSearch.Matches(player, "ace"));
        Assert.True(OnlinePlayerSearch.Matches(player, "1001"));
        Assert.True(OnlinePlayerSearch.Matches(player, "west"));
        Assert.True(OnlinePlayerSearch.Matches(player, "search"));
        Assert.False(OnlinePlayerSearch.Matches(player, "east"));
        Assert.True(OnlinePlayerSearch.Matches(player, "  "));
        var filtered = new[] { player, new OnlinePlayerDto { Name = "Other", PilotId = 8, Place = "East Server", Status = "Online" } }
            .Where(p => OnlinePlayerSearch.Matches(p, "west")).ToList();
        Assert.Single(filtered);
    }

    [Fact]
    public void Banning_A_Listed_Pilot_Id_Blocks_That_Player()
    {
        const double now = 1_000_000;
        var (status, _) = Players(now, Array.Empty<LiveCabinet>(), presence =>
            presence.Upsert(new PresenceReport { PilotId = 55, Name = "Short Id" }, now));
        var listed = OnlinePlayerList.From(status.Get(), "West Server");
        var pilot = Assert.Single(listed);

        var log = BanLog.Load(Path.Combine(_dir, "bans.json"), "srv1-aaaaaaaaaaaaaaaaaaaa");
        var added = log.Add(BanLog.ScopeLocal, BanLog.KindCardBan, pilot.PilotId.ToString(), "Griefing", null);
        Assert.True(added.Ok, added.Error);
        var hit = log.Hit(DateTimeOffset.UtcNow, new[] { ("card", "pilot:" + pilot.PilotId) });
        Assert.NotNull(hit);
        Assert.Equal("card_banned", hit!.Error);
        Assert.Contains("Griefing", hit.Message, StringComparison.Ordinal);

        Assert.True(log.Remove(added.Row!.Issuer, added.Row.Id).Ok);
        Assert.Null(log.Hit(DateTimeOffset.UtcNow, new[] { ("card", "pilot:" + pilot.PilotId) }));
    }

    [Fact]
    public void Online_Endpoint_Requires_The_Operator_And_Returns_Every_Player()
    {
        const double now = 1_000_000;
        var (status, _) = Players(now, new[] { new LiveCabinet(77, "searching", "Fes", 1) }, presence =>
            presence.Upsert(new PresenceReport { PilotId = 77, Name = "Visitor" }, now));
        var cfg = new CardServerConfig { ServerName = "West Server" };
        cfg.WebSetup.OperatorPasswordHash = OperatorPassword.Hash("operator-pass", 20_000);
        var access = new OperatorAccess(Options.Create(cfg));
        var ctl = Ctl(access, status, cfg, "192.168.1.40");

        var denied = ctl.Online();
        Assert.Equal(403, Code(denied));
        Assert.Null(denied.Value);
        Assert.DoesNotContain("Visitor", JsonSerializer.Serialize(denied.Result));

        var loopback = Ctl(access, status, cfg, "127.0.0.1").Online();
        Assert.Equal(403, Code(loopback));
        Assert.Null(loopback.Value);
        Assert.DoesNotContain("Visitor", JsonSerializer.Serialize(loopback.Result));

        var login = access.Login(IPAddress.Parse("192.168.1.40"), "operator-pass", out var session);
        Assert.Equal(OperatorAccess.LoginResult.Ok, login);
        var body = Ctl(access, status, cfg, "192.168.1.40", session).Online().Value!;
        var player = Assert.Single(body.Players);
        Assert.Equal("Visitor", player.Name);
        Assert.Equal(77u, player.PilotId);
        Assert.Equal("West Server", player.Place);
        Assert.Equal("Searching · Fes", player.Status);
        Assert.Equal("West Server", body.ServerName);
    }

    [Fact]
    public void Rooms_Endpoint_Lists_Rooms_Without_The_Code()
    {
        var store = new CustomRoomStore();
        var made = store.Create(1001, "Host", new CustomRoomOptions { Name = "Friday Night", TagType = 4 });
        Assert.Equal(CustomRoomStatus.Ok, made.Status);
        Assert.False(string.IsNullOrEmpty(made.Room!.Code));

        var cfg = new CardServerConfig { ServerName = "West Server" };
        cfg.WebSetup.OperatorPasswordHash = OperatorPassword.Hash("operator-pass", 20_000);
        var access = new OperatorAccess(Options.Create(cfg));
        var (status, _) = Players(10, Array.Empty<LiveCabinet>(), _ => { });
        Assert.Equal(OperatorAccess.LoginResult.Ok, access.Login(IPAddress.Loopback, "operator-pass", out var session));
        var denied = new OperatorConsoleController(access, status, Options.Create(cfg), store)
        {
            ControllerContext = new ControllerContext { HttpContext = Context("127.0.0.1", null) },
        };
        var ctl = new OperatorConsoleController(access, status, Options.Create(cfg), store)
        {
            ControllerContext = new ControllerContext { HttpContext = Context("127.0.0.1", session) },
        };

        Assert.Equal(403, Code(denied.Rooms()));
        var rooms = ctl.Rooms().Value!;
        var room = Assert.Single(rooms.Rooms);
        Assert.Equal("Friday Night", room.Name);
        Assert.Equal("Public", room.Kind);
        Assert.Equal("West Server", room.Place);
        var json = JsonSerializer.Serialize(rooms);
        Assert.DoesNotContain(made.Room.Code, json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Log_Tail_Keeps_The_Event_And_Drops_A_Forbidden_Field()
    {
        var line = "{\"v\":1,\"ts\":\"2026-12-17T03:04:05.000+00:00\",\"src\":\"mm\",\"ev\":\"room_end\",\"world\":\"Fes\",\"accessCode\":\"SECRETCODE\"}";
        var shown = OperatorLogTail.Format(line);
        Assert.NotNull(shown);
        Assert.Equal("room end", shown!.Event);
        Assert.Contains("Fes", shown.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRETCODE", shown.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("accessCode", shown.Detail, StringComparison.OrdinalIgnoreCase);

        var dir = Path.Combine(_dir, "events");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "events-20261217.jsonl"), line + "\n");
        var read = OperatorLogTail.Read(dir);
        Assert.Single(read);
        Assert.Equal("room end", read[0].Event);
    }

    [Fact]
    public void Peer_Summary_Keeps_Names_And_Leaves_Out_Addresses()
    {
        var json = JsonNode.Parse("""
            {"serverId":"srv-a","sharedQueues":true,"remoteTickets":3,"pendingRooms":1,"peers":[
              {"serverId":"srv-b","name":"East","enabled":true,"up":true,"paused":false,"version":"1.2.3","remoteTickets":2,"url":"http://secret.example:28090"}
            ]}
            """)!.AsObject();
        var view = OperatorConsoleController.FromPeers(json);
        Assert.True(view.SharedQueues);
        Assert.Equal(3, view.RemoteTickets);
        var peer = Assert.Single(view.Peers);
        Assert.Equal("East", peer.Name);
        Assert.True(peer.Up);
        var text = JsonSerializer.Serialize(view);
        Assert.DoesNotContain("secret.example", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("28090", text);
    }

    [Fact]
    public void Operator_Sees_The_Public_Address_And_The_Public_List_Does_Not()
    {
        var mm = new Matchmaker(fillAfter: 9999, allowPartial: false, softWait: 0, seed: 1) { StaleAfter = 1e9, NoCpuPartner = true };
        var entry = new Request.EntryMatching
        {
            ApplyId = 1,
            Myclient = new Client
            {
                NodeId = 42, PcbSerial = "SIM42", LocId = "JPN0JPN1", PrefCode = 13,
                GlobalIpaddress = "203.0.113.10", GlobalPort = 50000,
                NatMappingType = NatMappingType.NmEndpointIndependent,
                NatFilteringType = NatFilteringType.NfEndpointIndependent,
            },
            MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = 77 },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = 14 },
        };
        entry.Myclient.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        entry.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        entry.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        Assert.Equal(ErrorCode.Success, mm.Entry(entry, 1, "198.51.100.8"));

        var seat = Assert.Single(mm.CopyOperatorAddresses());
        Assert.Equal(77u, seat.PilotId);
        Assert.Equal("203.0.113.10", seat.PublicIp);
        Assert.Equal(50000u, seat.PublicPort);
        Assert.Equal("198.51.100.8", seat.SeenFrom);

        var (status, _) = Players(10, new[] { new LiveCabinet(77, "searching", "Fes", 1) }, presence =>
            presence.Upsert(new PresenceReport { PilotId = 77, Name = "Visitor" }, 10));
        var cfg = new CardServerConfig { ServerName = "West Server" };
        cfg.WebSetup.OperatorPasswordHash = OperatorPassword.Hash("operator-pass", 20_000);
        var access = new OperatorAccess(Options.Create(cfg));
        Assert.Equal(OperatorAccess.LoginResult.Ok, access.Login(IPAddress.Parse("192.168.1.40"), "operator-pass", out var session));
        var ctl = new OperatorConsoleController(access, status, Options.Create(cfg), null, null, mm)
        {
            ControllerContext = new ControllerContext { HttpContext = Context("192.168.1.40", session) },
        };
        var player = Assert.Single(ctl.Online().Value!.Players);
        Assert.Equal("203.0.113.10:50000", player.PublicAddress);
        Assert.Equal("198.51.100.8", player.SeenFrom);
        Assert.Equal("", player.Ipv6);

        var denied = new OperatorConsoleController(access, status, Options.Create(cfg), null, null, mm)
        {
            ControllerContext = new ControllerContext { HttpContext = Context("192.168.1.40", null) },
        };
        Assert.Equal(403, Code(denied.Online()));
        Assert.DoesNotContain("203.0.113.10", JsonSerializer.Serialize(denied.Online().Result));

        var publicJson = JsonSerializer.Serialize(status.Get());
        Assert.DoesNotContain("203.0.113.10", publicJson, StringComparison.Ordinal);
        Assert.DoesNotContain("publicAddress", publicJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ipv6", publicJson, StringComparison.OrdinalIgnoreCase);
    }

    private static OperatorConsoleController Ctl(OperatorAccess access, PlayerListStatus status, CardServerConfig cfg, string ip, string? session = null) =>
        new(access, status, Options.Create(cfg))
        {
            ControllerContext = new ControllerContext { HttpContext = Context(ip, session) },
        };

    private static DefaultHttpContext Context(string ip, string? session)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        if (session is not null) ctx.Request.Headers[OperatorAccess.SessionHeader] = session;
        return ctx;
    }

    private static int Code<T>(ActionResult<T> result) => result.Result is ObjectResult o ? o.StatusCode ?? 200 : 200;
}
