using System.Net;
using System.Text.Json;
using nue.protocol.mms;
using ServerInfinite.Lobbies;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// exvs2-lobbies 2026-11-18: GET /players. All data is fake (documentation IP ranges / made-up names).
public class PlayerListTests
{
    private uint _node = 800;

    private static readonly string[] Forbidden = {
        "chipid", "chip_id", "accesscode", "access_code", "cardid", "card_id",
        "amid", "am_id", "banapassport", "banapassportamid", "pcbserial", "pcb_serial", "serial",
        "nodeid", "node_id", "ip", "ipaddress", "ip_address", "globalip", "global_ip", "globalipaddress",
        "localip", "local_ip", "localipaddress", "port", "globalport", "localport", "locid", "loc_id",
        "prefcode", "pref_code", "prefecture", "nat", "natmapping", "natfiltering", "adapter", "ssid",
        "mac", "macaddress", "rtt", "rttms", "pingms", "address", "secret", "token", "session",
    };

    private static Client Cl(uint node, string ip, string? serial = null)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = serial ?? $"P{node}", LocId = $"SHOP{node}", PrefCode = 13, GlobalIpaddress = ip,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private Request.EntryMatching Entry(uint world, string ip = "203.0.113.5", string? serial = null, uint? node = null, uint am = 0, long attr2 = 0)
    {
        var me = node ?? ++_node;
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(me, ip, serial), MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = am != 0 ? am : me },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = attr2 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        return e;
    }

    private static Matchmaker New() => new(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1) { StaleAfter = 1e6 };

    private static void AssertPrivate(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Walk(doc.RootElement, "");
        Assert.DoesNotContain("203.0.113", json);
        Assert.DoesNotContain("198.51.100", json);
        Assert.DoesNotContain("PCB_SECRET", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SHOP", json);
        // [2026-12-17 friend id] the row's pilot id (Friend ID) is sent on purpose; ids and addresses above are still forbidden
    }

    private static void Walk(JsonElement e, string path)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in e.EnumerateObject())
            {
                var name = p.Name.ToLowerInvariant().Replace("-", "").Replace("_", "");
                Assert.False(Forbidden.Select(f => f.Replace("_", "")).Contains(name),
                    $"forbidden field '{p.Name}' at {path}");
                Walk(p.Value, path + "/" + p.Name);
            }
        }
        else if (e.ValueKind == JsonValueKind.Array)
        {
            var i = 0;
            foreach (var c in e.EnumerateArray()) Walk(c, path + $"[{i++}]");
        }
    }

    [Fact]
    public void SearchingCabinetsAppearUnnamedWhenThereIsNoPresence()
    {
        var mm = New();
        mm.Entry(Entry(23, ip: "203.0.113.77", serial: "PCB_SECRET1", am: 1000001), 0);
        var store = new PlayerPresenceStore();
        var list = store.Build(mm.GetStatusCounts(1), mm.GetLiveCabinets(1), 1, 90, 200, "test", 5,
            new DateTime(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc));
        Assert.Single(list.Players);
        Assert.Null(list.Players[0].Name);
        Assert.Equal("searching", list.Players[0].State);
        Assert.Equal("mix-match", list.Players[0].Mode);
        Assert.Equal("unknown", list.Players[0].Connection);
        Assert.Equal("unknown", list.Players[0].Quality);
        var json = JsonSerializer.Serialize(list);
        AssertPrivate(json);
        Assert.Equal(1, list.Searching);
    }

    [Fact]
    public void PresenceAddsNameAndBadges_AndAHiddenFlagIsIgnored()
    {
        var mm = New();
        mm.Entry(Entry(23, am: 1000001), 0);
        mm.Entry(Entry(23, ip: "198.51.100.7", am: 1000002), 0);
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Alice", Connection = "wired", Quality = "stable" }, 1);
        store.Upsert(new PresenceReport { PilotId = 1000002, Name = "Bob", Hidden = true, Connection = "wifi", Quality = "unstable" }, 1);
        var list = store.Build(mm.GetStatusCounts(2), mm.GetLiveCabinets(2), 2, 90, 200, "test", 5, DateTime.UtcNow);
        Assert.Equal(2, list.Players.Count);
        Assert.Equal("wired", list.Players.Single(p => p.Name == "Alice").Connection);
        Assert.Equal("stable", list.Players.Single(p => p.Name == "Alice").Quality);
        var bob = list.Players.Single(p => p.Name == "Bob");
        Assert.Equal("wifi", bob.Connection);
        Assert.Equal("unstable", bob.Quality);
        AssertPrivate(JsonSerializer.Serialize(list));
    }

    [Fact]
    public void IdlePresenceShowsWithoutASearchAndExpiresAfterTtl()
    {
        var mm = New();
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Carol", Connection = "wifi" }, 10);
        var live = store.Build(mm.GetStatusCounts(20), mm.GetLiveCabinets(20), 20, ttl: 90, 200, "test", 5, DateTime.UtcNow);
        Assert.Single(live.Players);
        Assert.Equal("Carol", live.Players[0].Name);
        Assert.Equal("idle", live.Players[0].State);
        var gone = store.Build(mm.GetStatusCounts(110), mm.GetLiveCabinets(110), 110, ttl: 90, 200, "test", 5, DateTime.UtcNow);
        Assert.Empty(gone.Players);
    }

    [Fact]
    public void OldClientCompatibility_MissingFieldsDefaultToUnknown()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "  " }, 1); // blank name ignored
        var mm = New();
        mm.Entry(Entry(13, am: 1000001, attr2: 3), 0); // class-solo, Ace
        var list = store.Build(mm.GetStatusCounts(1), mm.GetLiveCabinets(1), 1, 90, 200, "test", 5, DateTime.UtcNow);
        Assert.Single(list.Players);
        Assert.Null(list.Players[0].Name);
        Assert.Equal("unknown", list.Players[0].Connection);
        Assert.Equal("class-solo", list.Players[0].Mode);
        Assert.Equal(3u, list.Players[0].ClassId);
    }

    [Fact]
    public void SizeCapTruncatesSearchingFirstThenInMatchThenIdle()
    {
        var store = new PlayerPresenceStore();
        for (uint i = 1; i <= 5; i++)
            store.Upsert(new PresenceReport { PilotId = 2_000_000 + i, Name = "Idle" + i }, 1);
        var mm = New();
        mm.Entry(Entry(23, am: 1000001), 0);
        var list = store.Build(mm.GetStatusCounts(1), mm.GetLiveCabinets(1), 1, 90, maxPlayers: 3, "test", 5, DateTime.UtcNow);
        Assert.Equal(3, list.Players.Count);
        Assert.True(list.Truncated);
        Assert.Equal("searching", list.Players[0].State);
    }

    [Fact]
    public void ReplyIsCachedForCacheSeconds()
    {
        var calls = 0;
        double clock = 100;
        var store = new PlayerPresenceStore();
        var st = new PlayerListStatus(_ =>
        {
            calls++;
            return (new Matchmaker.StatusCounts(calls, 0, 0, 0), Array.Empty<LiveCabinet>());
        }, store, () => clock, () => new DateTime(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc), "v", 5);
        Assert.Equal(1, st.Get().Online);
        clock = 104;
        Assert.Equal(1, st.Get().Online);
        Assert.Equal(1, calls);
        clock = 105.5;
        Assert.Equal(2, st.Get().Online);
    }

    [Fact]
    public void NamesAreCleanedAndConnectionValuesAreNormalized()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "A\nB\tCxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxEXTRA", Connection = "Wi-Fi", Quality = "STABLE" }, 1);
        var list = store.Build(new Matchmaker.StatusCounts(1, 0, 0, 0), Array.Empty<LiveCabinet>(), 1, 90, 200, "t", 5, DateTime.UtcNow);
        Assert.Equal("unknown", list.Players[0].Connection); // "Wi-Fi" is not exactly "wifi"
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Dana", Connection = "wifi", Quality = "unstable" }, 1);
        list = store.Build(new Matchmaker.StatusCounts(1, 0, 0, 0), Array.Empty<LiveCabinet>(), 1, 90, 200, "t", 5, DateTime.UtcNow);
        Assert.Equal("Dana", list.Players[0].Name);
        Assert.Equal("wifi", list.Players[0].Connection);
        Assert.Equal("unstable", list.Players[0].Quality);
        Assert.True(list.Players[0].Name!.Length <= TagInviteStore.MaxNameLength);
    }

    [Theory]
    [InlineData("/players", true)]
    [InlineData("/PLAYERS", true)]
    [InlineData("/players/", true)]
    [InlineData("/players/x", false)]
    [InlineData("/playersx", false)]
    [InlineData("/", false)]
    [InlineData("/ui", false)]
    public void OnlyTheExactPlayersPathIsPublic(string path, bool allowed)
    {
        var internet = IPAddress.Parse("203.0.113.9");
        Assert.Equal(allowed, NetworkAccess.IsAllowed(AccessMode.PublicMatchmaker, path, internet, null,
            publicLeaderboard: true, publicStatus: true, publicPlayerList: true));
        if (NetworkAccess.IsPlayersPath(path))
            Assert.False(NetworkAccess.IsAllowed(AccessMode.PublicMatchmaker, path, internet, null, true, true, publicPlayerList: false));
        Assert.False(NetworkAccess.IsAllowed(AccessMode.LanOnly, path, internet, null, true, true, true));
        Assert.True(NetworkAccess.IsAllowed(AccessMode.LanOnly, path, IPAddress.Parse("192.168.1.72"), null, true, true, true));
    }

    [Fact]
    public void PublicPlayerListOffIsNotPublicOnTheInternet()
    {
        var internet = IPAddress.Parse("203.0.113.9");
        Assert.False(NetworkAccess.IsAllowed(AccessMode.PublicMatchmaker, "/players", internet));
    }

    [Fact]
    public void RateLimiterMatchesTheStatusDefaults()
    {
        var lim = new IpRateLimiter(60, 20);
        var ip = "203.0.113.9";
        for (var i = 0; i < 20; i++) Assert.True(lim.TryAcquire(ip, 0));
        Assert.False(lim.TryAcquire(ip, 0));
        Assert.True(lim.TryAcquire(ip, 60)); // a minute later a token has refilled
    }

    [Fact]
    public void InMatchCabinetsKeepTheirMode_AndAHiddenFlagIsStillListed()
    {
        var mm = New();
        var es = Enumerable.Range(0, 4).Select(_ => Entry(23, am: 1000001 + _node)).ToList();
        // fix am ids explicitly
        es.Clear();
        for (uint i = 0; i < 4; i++)
            es.Add(Entry(23, ip: $"203.0.113.{10 + i}", serial: $"S{i}", am: 1000001 + i));
        es.ForEach(e => mm.Entry(e, 0));
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 1).Room);
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Ann", Connection = "wired" }, 2);
        store.Upsert(new PresenceReport { PilotId = 1000002, Name = "Bea", Hidden = true }, 2);
        var list = store.Build(mm.GetStatusCounts(2), mm.GetLiveCabinets(2), 2, 90, 200, "t", 5, DateTime.UtcNow);
        Assert.Equal(0, list.Searching);
        Assert.Equal(4, list.InMatch);
        Assert.Equal(4, list.Players.Count);
        Assert.Contains(list.Players, p => p.Name == "Ann" && p.State == "inMatch");
        Assert.Contains(list.Players, p => p.Name == "Bea" && p.State == "inMatch");
        Assert.Equal(2, list.Players.Count(p => p.Name is null && p.State == "inMatch"));
        AssertPrivate(JsonSerializer.Serialize(list));
    }

    // ---- 2026-11-19 flair: favorite suit, badge, class/grade -------------------------------------------------

    [Fact]
    public void Flair_IdlePlayersShowCardClassGradeSuitAndBadge()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Ann", ClassId = 3, Grade = 4, FavMsId = 1234, BadgeId = 12 }, 1);
        var mm = New();
        var list = store.Build(mm.GetStatusCounts(1), mm.GetLiveCabinets(1), 1, 90, 200, "test", 5, DateTime.UtcNow);
        var r = Assert.Single(list.Players);
        Assert.Equal("idle", r.State);
        Assert.Equal(3u, r.ClassId);
        Assert.Equal(4u, r.Grade);
        Assert.Equal(1234u, r.FavMsId);
        Assert.Equal(12u, r.BadgeId);
        var json = JsonSerializer.Serialize(list);
        Assert.Contains("\"favMsId\":1234", json);
        Assert.Contains("\"badgeId\":12", json);
        Assert.Contains("\"grade\":4", json);
        AssertPrivate(json);
    }

    [Fact]
    public void Flair_OutOfRangeValuesAreBlankAndGradeNeedsAClass()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Bo", ClassId = 9, Grade = 4, FavMsId = 5_000_000, BadgeId = 70_000 }, 1);
        store.Upsert(new PresenceReport { PilotId = 1000002, Name = "Cy", ClassId = 2, Grade = 11 }, 1);
        var mm = New();
        var list = store.Build(mm.GetStatusCounts(1), mm.GetLiveCabinets(1), 1, 90, 200, "test", 5, DateTime.UtcNow);
        var bo = list.Players.Single(p => p.Name == "Bo");
        Assert.Equal(0u, bo.ClassId);
        Assert.Equal(0u, bo.Grade);
        Assert.Equal(0u, bo.FavMsId);
        Assert.Equal(0u, bo.BadgeId);
        var cy = list.Players.Single(p => p.Name == "Cy");
        Assert.Equal(2u, cy.ClassId);
        Assert.Equal(0u, cy.Grade);
        var json = JsonSerializer.Serialize(list);
        Assert.DoesNotContain("favMsId", json);   // unknown = left out
        Assert.DoesNotContain("badgeId", json);
        Assert.DoesNotContain("grade", json);
    }

    [Fact]
    public void Flair_AHiddenFlagStillShowsNameAndFlair()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Secret", Hidden = true, ClassId = 4, Grade = 1, FavMsId = 77, BadgeId = 5 }, 1);
        var mm = New();
        mm.Entry(Entry(13, am: 1000001, attr2: 4), 0);
        var list = store.Build(mm.GetStatusCounts(1), mm.GetLiveCabinets(1), 1, 90, 200, "test", 5, DateTime.UtcNow);
        var r = Assert.Single(list.Players);
        Assert.Equal("Secret", r.Name);
        Assert.Equal(4u, r.ClassId);
        Assert.Equal(1u, r.Grade);
        Assert.Equal(77u, r.FavMsId);
        Assert.Equal(5u, r.BadgeId);
    }

    [Fact]
    public void Flair_SearchingClassWinsAndGradeOnlyWhenItMatchesTheCard()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Dee", ClassId = 3, Grade = 4, FavMsId = 1 }, 1);
        var mm = New();
        mm.Entry(Entry(13, am: 1000001, attr2: 2), 0);   // searching with Valiant (e.g. team record)
        var list = store.Build(mm.GetStatusCounts(1), mm.GetLiveCabinets(1), 1, 90, 200, "test", 5, DateTime.UtcNow);
        var r = Assert.Single(list.Players);
        Assert.Equal("searching", r.State);
        Assert.Equal(2u, r.ClassId);
        Assert.Equal(0u, r.Grade);
        Assert.Equal(1u, r.FavMsId);

        var same = new PlayerPresenceStore();
        same.Upsert(new PresenceReport { PilotId = 1000001, Name = "Dee", ClassId = 3, Grade = 4 }, 1);
        var mm2 = New();
        mm2.Entry(Entry(13, am: 1000001, attr2: 3), 0);
        var r2 = Assert.Single(same.Build(mm2.GetStatusCounts(1), mm2.GetLiveCabinets(1), 1, 90, 200, "test", 5, DateTime.UtcNow).Players);
        Assert.Equal(3u, r2.ClassId);
        Assert.Equal(4u, r2.Grade);
    }

    [Fact]
    public void Level_IsShownOnTheRowClampedAndLeftOutWhenUnknown()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Eve", ClassId = 1, Level = 45 }, 1);
        store.Upsert(new PresenceReport { PilotId = 1000002, Name = "Fay", ClassId = 1, Level = 70_000 }, 1);
        store.Upsert(new PresenceReport { PilotId = 1000003, Name = "Gus", ClassId = 1 }, 1);   // an older Client: no level
        var mm = New();
        var list = store.Build(mm.GetStatusCounts(1), mm.GetLiveCabinets(1), 1, 90, 200, "test", 5, DateTime.UtcNow);
        Assert.Equal(45u, list.Players.Single(p => p.Name == "Eve").Level);
        Assert.Equal(0u, list.Players.Single(p => p.Name == "Fay").Level);
        Assert.Equal(0u, list.Players.Single(p => p.Name == "Gus").Level);
        var json = JsonSerializer.Serialize(list);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(json, "\"level\":"));   // only Eve's row carries one
        Assert.Contains("\"level\":45", json);
        AssertPrivate(json);

        // omitted keeps the last value; an explicit 0 clears it
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Eve", ClassId = 1 }, 2);
        Assert.Equal(45u, store.Build(mm.GetStatusCounts(2), mm.GetLiveCabinets(2), 2, 90, 200, "test", 5, DateTime.UtcNow).Players.Single(p => p.Name == "Eve").Level);
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Eve", ClassId = 1, Level = 0 }, 3);
        Assert.Equal(0u, store.Build(mm.GetStatusCounts(3), mm.GetLiveCabinets(3), 3, 90, 200, "test", 5, DateTime.UtcNow).Players.Single(p => p.Name == "Eve").Level);
    }

    [Fact]
    public void Flair_SearchingWithTheOtherBoardShowsThatBoardsGrade()
    {
        // the Client sends the better board (Ace 4) as the main class and the other one (Valiant 7) as the alternate
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Hal", ClassId = 3, Grade = 4, AltClassId = 2, AltGrade = 7 }, 1);
        var mm = New();
        mm.Entry(Entry(13, am: 1000001, attr2: 2), 0);   // searching in Valiant
        var r = Assert.Single(store.Build(mm.GetStatusCounts(1), mm.GetLiveCabinets(1), 1, 90, 200, "test", 5, DateTime.UtcNow).Players);
        Assert.Equal((2u, 7u), (r.ClassId, r.Grade));

        var idle = Assert.Single(store.Build(New().GetStatusCounts(1), New().GetLiveCabinets(1), 1, 90, 200, "test", 5, DateTime.UtcNow).Players);
        Assert.Equal((3u, 4u), (idle.ClassId, idle.Grade));   // idle: the main board

        // a class that is neither of the card's boards has no grade; no alternate (an older Client) keeps the old behavior
        var mm3 = New();
        mm3.Entry(Entry(13, am: 1000001, attr2: 4), 0);
        var other = Assert.Single(store.Build(mm3.GetStatusCounts(1), mm3.GetLiveCabinets(1), 1, 90, 200, "test", 5, DateTime.UtcNow).Players);
        Assert.Equal((4u, 0u), (other.ClassId, other.Grade));

        // the main class moving without a new alternate drops the old alternate (it belonged to the old pair)
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Hal", ClassId = 4, Grade = 9 }, 2);
        var mm4 = New();
        mm4.Entry(Entry(13, am: 1000001, attr2: 2), 0);
        var moved = Assert.Single(store.Build(mm4.GetStatusCounts(2), mm4.GetLiveCabinets(2), 2, 90, 200, "test", 5, DateTime.UtcNow).Players);
        Assert.Equal((2u, 0u), (moved.ClassId, moved.Grade));
        // an alternate is only kept with its class, and a row never carries the alternate's fields
        var json = JsonSerializer.Serialize(store.Build(mm4.GetStatusCounts(2), mm4.GetLiveCabinets(2), 2, 90, 200, "test", 5, DateTime.UtcNow));
        Assert.DoesNotContain("altClassId", json);
        Assert.DoesNotContain("altGrade", json);
    }

    [Fact]
    public void Flair_NewFieldsReadFromAReportBody()
    {
        var p = JsonSerializer.Deserialize<PresenceReport>("""{"pilotId":5,"classId":3,"grade":4,"level":88,"altClassId":2,"altGrade":6}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal((88u, 2u, 6u), (p.Level!.Value, p.AltClassId!.Value, p.AltGrade!.Value));
        var old = JsonSerializer.Deserialize<PresenceReport>("""{"pilotId":5,"classId":3}""", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Null(old.Level); Assert.Null(old.AltClassId); Assert.Null(old.AltGrade);
    }

    [Fact]
    public void Flair_OldCardServerReportWithoutFieldsStillWorks()
    {
        var n = JsonSerializer.Deserialize<PresenceReport>("""{"pilotId":5,"name":"Old"}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Null(n.FavMsId);
        Assert.Null(n.BadgeId);
        Assert.Null(n.Grade);
        var withFlair = JsonSerializer.Deserialize<PresenceReport>("""{"pilotId":5,"classId":1,"grade":10,"favMsId":42,"badgeId":3}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal((1u, 10u, 42u, 3u), (withFlair.ClassId, withFlair.Grade, withFlair.FavMsId, withFlair.BadgeId));
    }

    [Fact]
    public void Flair_OmittedHeartbeatKeepsPreviousSuitBadgeAndGrade()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport
        {
            PilotId = 1000001, Name = "Ann", Connection = "wired", ClassId = 3, Grade = 4,
            FavMsId = 1234, BadgeId = 12, ClientVersion = "exvs2-client/0.1.0", GameVersion = "IB-1.13-b106547",
        }, 1);
        // A later heartbeat that only refreshes name + connection (old or partial reporter) must not wipe flair.
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Ann", Connection = "wifi" }, 2);
        var mm = New();
        var r = Assert.Single(store.Build(mm.GetStatusCounts(2), mm.GetLiveCabinets(2), 2, 90, 200, "test", 5, DateTime.UtcNow).Players);
        Assert.Equal("wifi", r.Connection);
        Assert.Equal(3u, r.ClassId);
        Assert.Equal(4u, r.Grade);
        Assert.Equal(1234u, r.FavMsId);
        Assert.Equal(12u, r.BadgeId);
        Assert.Equal("exvs2-client/0.1.0", r.ClientVersion);
        Assert.Equal("IB-1.13-b106547", r.GameVersion);
    }

    [Fact]
    public void Flair_ExplicitZeroClearsSuitBadgeAndGrade()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Ann", ClassId = 3, Grade = 4, FavMsId = 1234, BadgeId = 12 }, 1);
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Ann", ClassId = 3, Grade = 0, FavMsId = 0, BadgeId = 0 }, 2);
        var mm = New();
        var r = Assert.Single(store.Build(mm.GetStatusCounts(2), mm.GetLiveCabinets(2), 2, 90, 200, "test", 5, DateTime.UtcNow).Players);
        Assert.Equal(3u, r.ClassId);
        Assert.Equal(0u, r.Grade);
        Assert.Equal(0u, r.FavMsId);
        Assert.Equal(0u, r.BadgeId);
    }

    [Fact]
    public void Flair_ClassChangeWithoutGradeClearsTheOldGrade()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Ann", ClassId = 3, Grade = 4, FavMsId = 9, BadgeId = 2 }, 1);
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Ann", ClassId = 2 }, 2);
        var mm = New();
        var r = Assert.Single(store.Build(mm.GetStatusCounts(2), mm.GetLiveCabinets(2), 2, 90, 200, "test", 5, DateTime.UtcNow).Players);
        Assert.Equal(2u, r.ClassId);
        Assert.Equal(0u, r.Grade);
        Assert.Equal(9u, r.FavMsId);
        Assert.Equal(2u, r.BadgeId);
    }

    [Fact]
    public void Flair_DefaultGameVersionIsIb113()
    {
        Assert.Equal("IB-1.13-b106547", BuildInfo.DefaultGameVersion);
        Assert.Equal(BuildInfo.DefaultGameVersion, BuildInfo.CleanVersion(BuildInfo.DefaultGameVersion));
    }
}
