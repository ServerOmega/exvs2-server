using System.Text.Json;
using ServerInfinite.Matchmaking;
using ServerInfinite.PlayerList;
using ServerInfinite.LmRelay;
using ServerInfinite.Models.Config;
using WebUIInfinite.Shared.Dto.PlayerList;
using Xunit;

namespace Server.Tests;

// exvs2-lobbies 2026-11-18: card-server presence, hide switch, /players probe parsing. Fake data only.
public class PlayerListCardTests
{
    [Fact]
    public void HideSwitchPersistsAndIsIndependentOfTheDefault()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pl-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "hidden.json");
            var a = new PlayerListIdentity(path);
            Assert.False(a.IsHidden(7));
            a.SetHidden(7, true);
            Assert.True(a.IsHidden(7));
            var b = new PlayerListIdentity(path);
            Assert.True(b.IsHidden(7));
            Assert.False(b.IsHidden(8));
            b.SetHidden(7, false);
            var c = new PlayerListIdentity(path);
            Assert.False(c.IsHidden(7));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void RelayLinkStatusReadsOnlyBadgesAndIgnoresSecrets()
    {
        var path = Path.Combine(Path.GetTempPath(), "relay-link-" + Guid.NewGuid().ToString("n") + ".json");
        File.WriteAllText(path, """
            {"connection":"wifi","quality":"unstable","rttMs":12,"adapter":"Intel Wi-Fi","ssid":"HomeNet","ip":"192.168.1.8","mac":"aa:bb"}
            """);
        try
        {
            var s = RelayLinkStatus.Read(path);
            Assert.Equal("wifi", s.Connection);
            Assert.Equal("unstable", s.Quality);
        }
        finally { File.Delete(path); }
        Assert.Equal("unknown", RelayLinkStatus.Read("/no/such/file").Connection);
    }

    [Fact]
    public async Task PresenceSenderPostsNameHiddenAndBadgesWithoutIdsInTheRelayFile()
    {
        var seen = new List<PresenceReport>();
        var client = new CaptureClient(seen);
        var id = new PlayerListIdentity();
        id.SetHidden(3, true);
        var link = Path.Combine(Path.GetTempPath(), "rl-" + Guid.NewGuid().ToString("n") + ".json");
        File.WriteAllText(link, """{"connection":"wired","quality":"stable"}""");
        try
        {
            var sender = new PresenceSender(client, id, new PlayerListConfigurations { RelayStatusFile = link, HeartbeatSeconds = 30, IdleAfterSeconds = 600, PresenceTtlSeconds = 90 });
            // Wire pilot id depends on ServerId; just check hidden + badges + name.
            sender.Note(3, "Erin");
            await Task.Delay(50);
            Assert.Single(seen);
            Assert.Equal("Erin", seen[0].Name);
            Assert.True(seen[0].Hidden);
            Assert.Equal("wired", seen[0].Connection);
            Assert.Equal("stable", seen[0].Quality);
            Assert.True(seen[0].PilotId != 0);
        }
        finally { File.Delete(link); }
    }

    [Fact]
    public void ApplyPlayersDropsUnknownFieldsAndCapsRows()
    {
        var json = """
            {"service":"exvs2-matchmaking","version":"test","online":2,"searching":1,"inMatch":1,"matches":1,
             "updatedAt":"2026-11-18T12:00:00Z","cacheSeconds":5,"truncated":false,
             "players":[
               {"name":"Fay","state":"searching","mode":"mix-match","connection":"wired","quality":"stable","classId":2,"pilotId":1000001,"ip":"203.0.113.9"},
               {"name":"TooLongName_0123456789_ABCDEFG","state":"nope","connection":"fiber","quality":"ok"}
             ]}
            """;
        var list = ServerBrowserService.ApplyPlayers(json);
        Assert.NotNull(list);
        Assert.True(list!.Success);
        Assert.Equal(2, list.Players.Count);
        Assert.Equal("Fay", list.Players[0].Name);
        Assert.Equal("searching", list.Players[0].State);
        Assert.Equal("wired", list.Players[0].Connection);
        Assert.Equal(2u, list.Players[0].ClassId);
        Assert.Equal("idle", list.Players[1].State);
        Assert.Equal("unknown", list.Players[1].Connection);
        Assert.True(list.Players[1].Name!.Length <= 32);
        var dumped = JsonSerializer.Serialize(list);
        Assert.DoesNotContain("pilotId", dumped, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("203.0.113", dumped);
        Assert.DoesNotContain("1000001", dumped);
    }

    [Fact]
    public void ApplyPlayersReadsVersionsAndOldMatchmakersShowUnknown()
    {
        var json = """
            {"service":"exvs2-matchmaking","version":"0.7.0+e2715a0","online":2,"searching":0,"inMatch":0,"matches":0,
             "players":[
               {"name":"New","state":"idle","connection":"wired","quality":"stable","clientVersion":"exvs2-client/0.1.0+abc1234","gameVersion":"v29"},
               {"name":"Old","state":"idle","connection":"wired","quality":"stable"},
               {"name":"Bad","state":"idle","clientVersion":"<img src=x>","gameVersion":"v29 \u0000"}
             ]}
            """;
        var list = ServerBrowserService.ApplyPlayers(json)!;
        Assert.Equal("exvs2-client/0.1.0+abc1234", list.Players[0].ClientVersion);
        Assert.Equal("v29", list.Players[0].GameVersion);
        Assert.Equal("unknown", list.Players[1].ClientVersion);
        Assert.Equal("unknown", list.Players[1].GameVersion);
        Assert.Equal("imgsrcx", list.Players[2].ClientVersion);
        Assert.Equal("v29", list.Players[2].GameVersion);
    }

    [Fact]
    public void ApplyStatusKeepsTheServerVersion()
    {
        var item = new WebUIInfinite.Shared.Dto.Response.ServerBrowserItem();
        ServerBrowserService.ApplyStatus(item, """{"service":"exvs2-matchmaking","version":"0.7.0+e2715a0","online":1,"searching":0,"inMatch":0}""");
        Assert.Equal("0.7.0+e2715a0", item.Version);
        var old = new WebUIInfinite.Shared.Dto.Response.ServerBrowserItem();
        ServerBrowserService.ApplyStatus(old, """{"service":"exvs2-matchmaking","version":"0.6.0-dev","online":1,"searching":0,"inMatch":0}""");
        Assert.Equal("0.6.0-dev", old.Version);
        var none = new WebUIInfinite.Shared.Dto.Response.ServerBrowserItem();
        ServerBrowserService.ApplyStatus(none, """{"online":1,"searching":0,"inMatch":0}""");
        Assert.Null(none.Version);
    }

    [Fact]
    public async Task PresenceSenderReportsItsVersionAndTheGameVersion()
    {
        var seen = new List<PresenceReport>();
        var sender = new PresenceSender(new CaptureClient(seen), new PlayerListIdentity(), new PlayerListConfigurations { RelayStatusFile = "/no/such/file" });
        sender.Note(4, "Ivy");
        await Task.Delay(50);
        Assert.Single(seen);
        Assert.Equal(BuildInfo.ClientVersion, seen[0].ClientVersion);
        Assert.StartsWith("server-infinite/" + BuildInfo.SemVer, seen[0].ClientVersion);
        Assert.Equal("IB-1.13-b106547", seen[0].GameVersion);

        var seen2 = new List<PresenceReport>();
        var custom = new PresenceSender(new CaptureClient(seen2), new PlayerListIdentity(), new PlayerListConfigurations { RelayStatusFile = "/no/such/file", GameVersion = "v30" });
        custom.Note(4, "Ivy");
        await Task.Delay(50);
        Assert.Equal("v30", seen2[0].GameVersion);
    }

    [Fact]
    public void EndpointUriRewritesToPlayersAndRejectsOddPaths()
    {
        var u = ServerBrowserService.PlayersUri("la.example.org:28090/match");
        Assert.NotNull(u);
        Assert.Equal("/players", u!.AbsolutePath);
        Assert.Equal(28090, u.Port);
        Assert.Null(ServerBrowserService.EndpointUri("http://x:28090", "/status/x"));
        Assert.Null(ServerBrowserService.EndpointUri("http://x:28090", "/status?q=1"));
        Assert.NotNull(ServerBrowserService.StatusUri("http://x:28090/players"));
        Assert.Equal("/status", ServerBrowserService.StatusUri("http://x:28090/players")!.AbsolutePath);
    }

    [Fact]
    public void SysfsWirelessHelperRejectsUnsafeNames()
    {
        Assert.False(ConnectionType.HasWirelessSysfs("../etc"));
        Assert.False(ConnectionType.HasWirelessSysfs("wlan0/../../etc"));
        Assert.False(ConnectionType.HasWirelessSysfs(""));
        Assert.False(ConnectionType.HasWirelessSysfs(null));
    }

    [Fact]
    public async Task InProcessPresenceClientWritesTheStore()
    {
        var store = new PlayerPresenceStore();
        var client = new InProcessPresenceClient(store, () => 5);
        await client.SendAsync(new PresenceReport { PilotId = 9, Name = "Gale" });
        var list = store.Build(new Matchmaker.StatusCounts(1, 0, 0, 0), Array.Empty<LiveCabinet>(), 5, 90, 200, "t", 5, DateTime.UtcNow);
        Assert.Equal("Gale", list.Players[0].Name);
        Assert.Equal("idle", list.Players[0].State);
    }

    // ---- 2026-11-19 flair --------------------------------------------------------------------------------

    [Fact]
    public async Task PresenceSenderSendsFlairAndKeepsItOnLaterNotes()
    {
        var seen = new List<PresenceReport>();
        var sender = new PresenceSender(new CaptureClient(seen), new PlayerListIdentity(), new PlayerListConfigurations { RelayStatusFile = "/no/such/file" });
        sender.Note(4, "Ivy", new CardFlair(1234, 12, 3, 4));
        await Task.Delay(50);
        Assert.Equal((1234u, 12u, 3u, 4u), (seen[0].FavMsId, seen[0].BadgeId, seen[0].ClassId, seen[0].Grade));
        sender.Note(4, "Ivy");   // e.g. a hide/show toggle: no flair given, keep what LoadCard read
        await Task.Delay(50);
        Assert.Equal(1234u, seen[^1].FavMsId);
        Assert.Equal(3u, seen[^1].ClassId);
    }

    [Fact]
    public async Task PresenceSenderSendsNoFlairForAHiddenCard()
    {
        var dir = Path.Combine(Path.GetTempPath(), "flair-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var identity = new PlayerListIdentity(Path.Combine(dir, "hidden.json"));
            identity.SetHidden(4, true);
            var seen = new List<PresenceReport>();
            var sender = new PresenceSender(new CaptureClient(seen), identity, new PlayerListConfigurations { RelayStatusFile = "/no/such/file" });
            sender.Note(4, "Ivy", new CardFlair(1234, 12, 3, 4));
            await Task.Delay(50);
            Assert.True(seen[0].Hidden);
            Assert.Equal((0u, 0u, 0u, 0u), (seen[0].FavMsId, seen[0].BadgeId, seen[0].ClassId, seen[0].Grade));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void CardFlairCleanDropsOutOfRange()
    {
        Assert.Equal(new CardFlair(0, 0, 0, 0), new CardFlair(5_000_000, 70_000, 7, 3).Clean());
        Assert.Equal(new CardFlair(5, 6, 4, 0), new CardFlair(5, 6, 4, 11).Clean());
    }

    [Fact]
    public void ApplyPlayersReadsFlairAndBlanksBadValues()
    {
        var json = """
            {"online":2,"searching":0,"inMatch":0,"players":[
              {"name":"Ann","state":"idle","classId":3,"grade":4,"favMsId":1234,"badgeId":12},
              {"name":"Bad","state":"idle","classId":0,"grade":4,"favMsId":-3,"badgeId":99999999},
              {"name":"Old","state":"idle"}]}
            """;
        var list = ServerBrowserService.ApplyPlayers(json)!;
        Assert.Equal((3u, 4u, 1234u, 12u), (list.Players[0].ClassId, list.Players[0].Grade, list.Players[0].FavMsId, list.Players[0].BadgeId));
        Assert.Equal((0u, 0u, 0u, 0u), (list.Players[1].ClassId, list.Players[1].Grade, list.Players[1].FavMsId, list.Players[1].BadgeId));
        Assert.Equal((0u, 0u, 0u), (list.Players[2].Grade, list.Players[2].FavMsId, list.Players[2].BadgeId));
    }

    [Fact]
    public void FlairLabelsComeFromTheOperatorFileThenFallbackThenId()
    {
        var labels = PlayerFlairLabels.Parse("""
            {"suits":{"1234":"My Suit","0":"zero","x":"bad","7":"  \u0001 Ctl "},"badges":{"12":"Gold"}, }
            """);
        Assert.Equal("My Suit", labels.Suit(1234));
        Assert.Equal("Ctl", labels.Suit(7));
        Assert.Equal("Table name", labels.Suit(55, id => id == 55 ? "Table name" : null));
        Assert.Equal("MS #56", labels.Suit(56, _ => "-"));
        Assert.Equal("MS #99", labels.Suit(99));
        Assert.Equal("—", labels.Suit(0));
        Assert.Equal("Gold", labels.Badge(12));
        Assert.Equal("Badge #13", labels.Badge(13));
        Assert.Equal("—", labels.Badge(0));
        Assert.Equal(0, PlayerFlairLabels.Parse("not json").SuitCount);
        Assert.Equal("Ace 3", PlayerFlairLabels.ClassGrade(3, 3));
        Assert.Equal("Extreme", PlayerFlairLabels.ClassGrade(4, 0));
        Assert.Equal("—", PlayerFlairLabels.ClassGrade(0, 3));
    }

    [Fact]
    public void ShippedLabelsFileIsEmptyAndParses()
    {
        var root = AppContext.BaseDirectory;
        string? file = null;
        for (var d = new DirectoryInfo(root); d is not null; d = d.Parent)
        {
            var f = Path.Combine(d.FullName, "WebUIInfinite", "Client", "wwwroot", "data", "playerlist-labels.json");
            if (File.Exists(f)) { file = f; break; }
        }
        Assert.NotNull(file);
        var l = PlayerFlairLabels.Parse(File.ReadAllText(file!));
        Assert.Equal(0, l.SuitCount);
        Assert.Equal(0, l.BadgeCount);
    }

    private sealed class CaptureClient : IPresenceClient
    {
        private readonly List<PresenceReport> _seen;
        public CaptureClient(List<PresenceReport> seen) => _seen = seen;
        public Task SendAsync(PresenceReport report, CancellationToken ct = default)
        {
            _seen.Add(report);
            return Task.CompletedTask;
        }
    }
}

public class PresenceLeaveTests
{
    [Fact]
    public void Presence_leave_removes_the_row_immediately()
    {
        var store = new PlayerPresenceStore();
        var c = new ServerInfinite.Controllers.PresenceController(store);
        Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(c.Post(new PresenceReport { PilotId = 90001, Name = "SIM-A" }));
        Assert.True(store.CardIn(90001, 0, 90));
        var left = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(c.Post(new PresenceReport { PilotId = 90001, Leave = true }));
        var json = JsonSerializer.Serialize(left.Value);
        Assert.Contains("\"left\":true", json.Replace(" ", ""));
        Assert.False(store.CardIn(90001, 0, 90));
        var list = store.Build(new Matchmaker.StatusCounts(0, 0, 0, 0), Array.Empty<LiveCabinet>(), 0, 90, 200, "t", 5, DateTime.UtcNow);
        Assert.Empty(list.Players);
    }
}
