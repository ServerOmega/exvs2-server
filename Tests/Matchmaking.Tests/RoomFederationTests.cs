using System.Text.Json.Nodes;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-11-23 room federation] Custom rooms across federated servers: a room code works whichever server each
/// cab is on. The room's home (its block is in the room id) hosts the match with the normal cross-server offer / commit.</summary>
public sealed class RoomFederationTests : IDisposable
{
    private const uint RoomSolo = 6;   // Custom Match solo (shuffle) world
    private readonly string _root = Path.Combine(Path.GetTempPath(), "roomfed-" + Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static PlayerConn Wired() => new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 };

    private sealed class Site
    {
        public FedServer S = null!;
        public CustomRoomStore Store = null!;
        public FedRooms Rooms = null!;
        public DateTime Now = new(2026, 11, 23, 20, 0, 0, DateTimeKind.Utc);
    }

    /// <summary>LA, Paris, Taipei stand-ins, fully peered, each with its own room store wired like Program does.</summary>
    private (FedWorld W, Site La, Site Fr, Site Tw) Three(Action<FederationConfigurations>? tweak = null, bool rooms = true)
    {
        var w = new FedWorld();
        var sites = new List<Site>();
        foreach (var (name, block) in new[] { ("la", 101), ("fr", 202), ("tw", 303) })
        {
            var site = new Site();
            site.Store = new CustomRoomStore(Path.Combine(_root, name, "custom_rooms.json"))
            {
                Zone = TimeZoneInfo.Utc, HomeBlock = () => (uint)block,
            };
            site.Store.UtcNow = () => site.Now;
            var st = site.Store;
            site.S = w.Add(name, block, tweak: c => { c.SharedRooms = rooms; tweak?.Invoke(c); }, mmTweak: mm =>
            {
                mm.CustomRoomFesRule = id => st.GetById(id)?.FesRuleType;
                mm.FedRoomOpenHere = id => st.GetById(id) != null;
            });
            sites.Add(site);
        }
        w.Start();
        foreach (var site in sites) site.Rooms = new FedRooms(site.Store, site.S.Node, rooms);
        return (w, sites[0], sites[1], sites[2]);
    }

    private static uint Pilot(Site s, uint n) => (uint)(s.S.Block * 1_000_000 + 900_000 + n);

    private static (uint Node, uint Am) Search(FedWorld w, Site s, uint roomId, double waited = 1) =>
        w.Enter(s.S, RoomSolo, Wired(), waited: waited, attr2: roomId) is var e ? (e.Node, e.Am) : default;

    // ---------------- room ids ----------------

    [Fact]
    public void RoomIds_CarryTheHomeBlock_AndStayBelow2Pow31()
    {
        var st = new CustomRoomStore { Zone = TimeZoneInfo.Utc, HomeBlock = () => 4000 & 0xFFF };
        var r = st.Create(4000_000_001, "owner").Room!;
        Assert.True(r.RoomId <= 0x7FFFFFFF);
        Assert.Equal(4000u & 0xFFF, CustomRoomStore.BlockOfRoom(r.RoomId));
        Assert.Equal(1u, r.RoomId & CustomRoomStore.RoomSeqMask);
        // single-server ids (federation off) are unchanged: 1, 2, 3 ... and name no home
        var legacy = new CustomRoomStore { Zone = TimeZoneInfo.Utc };
        Assert.Equal(1u, legacy.Create(1, "a").Room!.RoomId);
        Assert.Equal(2u, legacy.Create(2, "b").Room!.RoomId);
        Assert.Equal(0u, CustomRoomStore.BlockOfRoom(2));
        Assert.Equal(0u, CustomRoomStore.BlockOfRoom(-5));
    }

    [Fact]
    public void RoomIds_SurviveARestart_AndNeverRepeatAnOpenRoom()
    {
        var path = Path.Combine(_root, "ids", "custom_rooms.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var a = new CustomRoomStore(path) { Zone = TimeZoneInfo.Utc, HomeBlock = () => 7 };
        var first = a.Create(7_000_001, "x").Room!.RoomId;
        var b = new CustomRoomStore(path) { Zone = TimeZoneInfo.Utc, HomeBlock = () => 7 };
        var second = b.Create(7_000_002, "y").Room!.RoomId;
        Assert.NotEqual(first, second);
        Assert.Equal(7u, CustomRoomStore.BlockOfRoom(second));
    }

    // ---------------- matching across servers ----------------

    [Fact]
    public async Task FourCabsOnThreeServers_SameRoomCode_OneMatchHostedByTheRoomsHome()
    {
        var (w, la, fr, tw) = Three();
        var room = la.Store.Create(Pilot(la, 1), "owner", new CustomRoomOptions { Name = "Nice Nature", TagType = 4 }).Room!;
        Assert.Equal(101u, CustomRoomStore.BlockOfRoom(room.RoomId));
        await w.Pump(1);   // descriptors
        var a = Search(w, la, room.RoomId);
        var b = Search(w, la, room.RoomId);
        var c = Search(w, tw, room.RoomId);
        var d = Search(w, fr, room.RoomId);
        await w.Pump(5);
        var rooms = new[] { (la, a.Node), (la, b.Node), (tw, c.Node), (fr, d.Node) }.Select(x => w.Room(x.Item1.S, x.Item2)).ToList();
        Assert.All(rooms, Assert.NotNull);
        Assert.Single(rooms.Select(r => r!.RoomId).Distinct());
        Assert.True(Matchmaker.IsFedRoomId(rooms[0]!.RoomId));
        Assert.Equal(4, rooms[0]!.Clients.Count);
        Assert.Equal(new[] { a.Node, b.Node, c.Node, d.Node }.OrderBy(x => x), rooms[0]!.Clients.Select(x => x.Client.NodeId).OrderBy(x => x));
        Assert.Equal(2, rooms[0]!.Clients.Count(x => x.GroupId == 0));
        // the room's home hosted, whatever the server-id order; the others only took their own cabs
        Assert.Equal(la.S.Node.SelfId, la.S.Node.HostOfRoom(rooms[0]!.RoomId));
        Assert.Equal(1, la.S.Mm.FedCounters().Committed);
        Assert.Equal(0, fr.S.Mm.FedCounters().Committed + tw.S.Mm.FedCounters().Committed);
        Assert.Equal(1, fr.S.Mm.FedCounters().HomeCommits);
        Assert.Equal(1, tw.S.Mm.FedCounters().HomeCommits);
        Assert.Equal(1, la.S.Mm.FedRoomRooms);
        var rec = Assert.Single(la.S.Node.Records);
        foreach (var (s, am) in new[] { (la, a.Am), (la, b.Am), (tw, c.Am), (fr, d.Am) })
            Assert.Contains($"{s.S.Key.ServerId}/{am}", rec.ToJsonString());
    }

    [Fact]
    public async Task RoomWithNobodyFromItsHome_IsStillHostedThere()
    {
        var (w, la, fr, tw) = Three();
        // the room is on the server with the HIGHEST id, so the normal "lower id hosts" rule would pick another server
        var home = new[] { la, fr, tw }.OrderBy(s => s.S.Key.ServerId, StringComparer.Ordinal).Last();
        var others = new[] { la, fr, tw }.Where(s => s != home).ToList();
        var room = home.Store.Create(Pilot(home, 1), "owner").Room!;
        await w.Pump(1);
        var cabs = new[] { others[0], others[0], others[1], others[1] }.Select(s => (s, Search(w, s, room.RoomId))).ToList();
        await w.Pump(5);
        var got = cabs.Select(x => w.Room(x.s.S, x.Item2.Node)).ToList();
        Assert.All(got, Assert.NotNull);
        Assert.Single(got.Select(r => r!.RoomId).Distinct());
        Assert.Equal(home.S.Node.SelfId, home.S.Node.HostOfRoom(got[0]!.RoomId));
        Assert.Equal(1, home.S.Mm.FedCounters().Committed);
    }

    [Fact]
    public async Task TwoRooms_NeverMix_AndPublicCrossMatchingStillWorks()
    {
        var (w, la, fr, tw) = Three();
        var r1 = la.Store.Create(Pilot(la, 1), "o1").Room!;
        var r2 = fr.Store.Create(Pilot(fr, 1), "o2").Room!;
        await w.Pump(1);
        var x = new[] { Search(w, la, r1.RoomId), Search(w, tw, r1.RoomId), Search(w, la, r2.RoomId), Search(w, tw, r2.RoomId) };
        // a public 1on1 pair across servers at the same time
        var p1 = w.Enter(la.S, 20, Wired());
        var p2 = w.Enter(fr.S, 20, Wired());
        await w.Pump(5);
        Assert.All(x, c => Assert.Null(w.Room(la.S, c.Node) ?? w.Room(tw.S, c.Node)));   // two per room: no room yet
        var pr = w.Room(la.S, p1.Node);
        Assert.NotNull(pr);
        Assert.Equal(pr!.RoomId, w.Room(fr.S, p2.Node)!.RoomId);
    }

    [Fact]
    public async Task OwnRoomSearches_AreNeverSentToPeers_AndForwardedOnesOnlyToTheHome()
    {
        var (w, la, fr, tw) = Three();
        var room = la.Store.Create(Pilot(la, 1), "owner").Room!;
        await w.Pump(1);
        Search(w, la, room.RoomId);
        Search(w, fr, room.RoomId);
        await w.Pump(2);
        Assert.Equal(0, fr.S.Mm.RemoteTicketCount());   // LA's own room search stays on LA
        Assert.Equal(0, tw.S.Mm.RemoteTicketCount());   // Paris's search for LA's room goes to LA only
        Assert.Equal(1, la.S.Mm.RemoteTicketCount(fr.S.Key.ServerId));
    }

    [Fact]
    public async Task HomeDown_SearchesFallBackToTheirOwnServer_NoHang()
    {
        var (w, la, fr, tw) = Three();
        var room = la.Store.Create(Pilot(la, 1), "owner").Room!;
        await w.Pump(1);
        w.Board.Down.Add(la.S.Url);
        w.Offset += 30;   // LA has not answered for longer than PeerDownAfterSeconds
        await w.Pump(1);
        var cabs = Enumerable.Range(0, 4).Select(_ => Search(w, fr, room.RoomId)).ToList();
        await w.Pump(3);
        var got = cabs.Select(c => w.Room(fr.S, c.Node)).ToList();
        Assert.All(got, Assert.NotNull);
        Assert.False(Matchmaker.IsFedRoomId(got[0]!.RoomId));   // a plain local room on Paris
        Assert.True(fr.S.Mm.FedRoomFallbacks >= 1);
        Assert.Contains(fr.S.Log, l => l.Contains("ROOM-FED") && l.Contains("searching on this server only"));
    }

    [Fact]
    public async Task RoomClosedOnItsHome_PeersAreToldAndStopSending()
    {
        var (w, la, fr, tw) = Three();
        var room = la.Store.Create(Pilot(la, 1), "owner").Room!;
        await w.Pump(1);
        Assert.True(la.Store.Close(room.Code, Pilot(la, 1)).Ok);   // owner closed it (same path as expiry / daily reset)
        var c = Search(w, fr, room.RoomId);
        await w.Pump(3);
        Assert.Equal(0, la.S.Mm.RemoteTicketCount());
        Assert.Equal(1, fr.S.Mm.FedRoomGone);
        Assert.Contains(fr.S.Log, l => l.Contains("closed on its home"));
        Assert.Null(w.Room(fr.S, c.Node));
    }

    [Fact]
    public async Task DailyReset_ExpiresTheRoom_AndItsForwardedSearches()
    {
        var (w, la, fr, tw) = Three();
        var room = la.Store.Create(Pilot(la, 1), "owner").Room!;
        await w.Pump(1);
        la.Now = room.ExpiresUtc.AddSeconds(1);   // the home's day reset passed
        Search(w, tw, room.RoomId);
        await w.Pump(3);
        Assert.Null(la.Store.GetById(room.RoomId));
        Assert.Equal(1, tw.S.Mm.FedRoomGone);
    }

    [Fact]
    public async Task SharedRoomsOff_RoomsStaySingleServer()
    {
        var (w, la, fr, tw) = Three(rooms: false);
        la.Store.HomeBlock = () => 0;   // Program only puts the block in ids when SharedRooms is on
        var room = la.Store.Create(Pilot(la, 1), "owner").Room!;
        Assert.Equal(0u, CustomRoomStore.BlockOfRoom(room.RoomId));
        await w.Pump(1);
        Search(w, fr, room.RoomId);
        await w.Pump(2);
        Assert.Equal(0, la.S.Mm.RemoteTicketCount());
        Assert.Null((await fr.Rooms.JoinAsync(room.Code, Pilot(fr, 2), "p")).Room);
    }

    // ---------------- results: claims land once, the host decides once ----------------

    [Fact]
    public async Task ResultClaims_FromEveryHome_LandOnceOnTheRoomsHome()
    {
        var (w, la, fr, tw) = Three();
        var watches = new Dictionary<Site, FedResultWatch>();
        foreach (var s in new[] { la, fr, tw })
        {
            var cfg = new FedMatchLogConfigurations { Enabled = true };
            s.S.Cfg.MatchLog = cfg;
            watches[s] = new FedResultWatch(new FedMatchLog(Path.Combine(_root, "log-" + s.S.Name), s.S.Key, cfg), s.S.Key, cfg);
            s.S.Node.Watch = watches[s];
        }
        var room = la.Store.Create(Pilot(la, 1), "owner").Room!;
        await w.Pump(1);
        var cabs = new[] { (la, Search(w, la, room.RoomId)), (la, Search(w, la, room.RoomId)), (tw, Search(w, tw, room.RoomId)), (fr, Search(w, fr, room.RoomId)) };
        await w.Pump(5);
        var match = w.Room(la.S, cabs[0].Item2.Node)!;
        foreach (var (s, c) in cabs)
        {
            var team = match.Clients.First(x => x.Client.NodeId == c.Node).GroupId;
            s.S.Node.ResultSaved(c.Am, match.RoomId, win: team == 0, "h");
            s.S.Node.ResultSaved(c.Am, match.RoomId, win: team == 0, "h");   // a card server retry: still one claim
        }
        await w.Pump(4);
        var host = watches[la];
        Assert.Equal(2, host.ClaimsFromPeers);   // Paris + Taipei, once each
        Assert.Equal(1, host.VerifiedCount);
        Assert.Equal(0, host.DisputedCount + host.IncompleteCount);
        Assert.Equal(0, watches[fr].VerifiedCount + watches[tw].VerifiedCount);
        Assert.True(host.Log.Verify().Ok);
    }

    // ---------------- room API forwarding (join / list / pick / leave on another server) ----------------

    [Fact]
    public async Task JoinByCodeOnAnotherServer_ForwardsToTheHome_AndThePickWorksThere()
    {
        var (w, la, fr, tw) = Three();
        var room = la.Store.Create(Pilot(la, 1), "owner", new CustomRoomOptions { Name = "Nice Nature" }).Room!;
        await w.Pump(1);
        var p = Pilot(fr, 7);
        var j = await fr.Rooms.JoinAsync(room.Code.ToLowerInvariant(), p, "Kamille");
        Assert.True(j.Ok, j.Error);
        Assert.Equal(room.RoomId, j.Room!.RoomId);
        Assert.Equal(la.S.Node.SelfId, j.Room.HomeServerId);
        Assert.Equal("la", j.Room.HomeServer);
        Assert.Contains(p, la.Store.Get(room.Code)!.Members);   // the home is the authority
        var list = await fr.Rooms.RoomsForAsync(p);
        Assert.Equal(room.RoomId, Assert.Single(list).RoomId);
        Assert.True((await fr.Rooms.RegisterAsync(p, room.RoomId)).Ok);
        var sel = await fr.Rooms.SelectedForAsync(p);
        Assert.Equal(room.RoomId, sel!.RoomId);
        Assert.Equal("Nice Nature", sel.Name);
        var look = await tw.Rooms.GetAsync(room.Code);
        Assert.Equal(2, look!.MemberCount);
        Assert.Empty(look.Members);   // a lookup never shows member ids
        Assert.True((await fr.Rooms.LeaveAsync(room.Code, p)).Ok);
        Assert.DoesNotContain(p, la.Store.Get(room.Code)!.Members);
        Assert.Empty(await fr.Rooms.RoomsForAsync(p));
        Assert.Null(await fr.Rooms.SelectedForAsync(p));
    }

    [Fact]
    public async Task JoinPublicById_OnAnotherServer_ForwardsToTheHome_PrivateRoomsRefused()
    {
        // [2026-12-08 presence] the player list's join link: a public room by id, no code
        var (w, la, fr, _) = Three();
        var pub = la.Store.Create(Pilot(la, 1), "owner", new CustomRoomOptions { Name = "Open", TagType = 4 }).Room!;
        var priv = la.Store.Create(Pilot(la, 2), "owner2", new CustomRoomOptions { Name = "Closed", TagType = 2 }).Room!;
        await w.Pump(1);
        var p = Pilot(fr, 9);
        var j = await fr.Rooms.JoinPublicAsync(pub.RoomId, p, "Fa");
        Assert.True(j.Ok, j.Error);
        Assert.Contains(p, la.Store.Get(pub.Code)!.Members);
        Assert.Equal(pub.RoomId, Assert.Single(await fr.Rooms.RoomsForAsync(p)).RoomId);
        Assert.True((await fr.Rooms.RegisterAsync(p, pub.RoomId)).Ok);
        Assert.Equal(pub.RoomId, fr.Store.FindAnyById(pub.RoomId)!.RoomId);   // the player list on Paris can name it
        var no = await fr.Rooms.JoinPublicAsync(priv.RoomId, Pilot(fr, 10), "Fb");
        Assert.Equal(CustomRoomStatus.NotFound, no.Status);
        Assert.DoesNotContain(Pilot(fr, 10), la.Store.Get(priv.Code)!.Members);
    }

    [Fact]
    public async Task JoinForwarding_KeepsMaxPlayers_AndOwnerClose()
    {
        var (w, la, fr, tw) = Three();
        var room = la.Store.Create(Pilot(la, 1), "owner", new CustomRoomOptions { MemberLimit = 2 }).Room!;
        await w.Pump(1);
        Assert.True((await fr.Rooms.JoinAsync(room.Code, Pilot(fr, 1), "a")).Ok);
        Assert.Equal(CustomRoomStatus.Full, (await tw.Rooms.JoinAsync(room.Code, Pilot(tw, 1), "b")).Status);
        // the owner closes it from home; Paris' copy goes away on its next list
        Assert.True(la.Store.Close(room.Code, Pilot(la, 1)).Ok);
        Assert.Empty(await fr.Rooms.RoomsForAsync(Pilot(fr, 1)));
    }

    [Fact]
    public async Task HomeDown_RoomApiSaysSo_InsteadOfHanging()
    {
        var (w, la, fr, tw) = Three();
        var room = la.Store.Create(Pilot(la, 1), "owner").Room!;
        await w.Pump(1);
        var p = Pilot(fr, 3);
        Assert.True((await fr.Rooms.JoinAsync(room.Code, p, "a")).Ok);
        Assert.True((await fr.Rooms.RegisterAsync(p, room.RoomId)).Ok);
        w.Board.Down.Add(la.S.Url);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var leave = await fr.Rooms.LeaveAsync(room.Code, p);
        Assert.Equal(CustomRoomStatus.HomeUnreachable, leave.Status);
        Assert.Contains("la", leave.Error);
        var join = await tw.Rooms.JoinAsync(room.Code, Pilot(tw, 3), "b");
        Assert.Equal(CustomRoomStatus.HomeUnreachable, join.Status);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10));
        // the list and the cab's pick still answer from the last copy
        Assert.Single(await fr.Rooms.RoomsForAsync(p));
        fr.Rooms.SelectedCacheFor = TimeSpan.Zero;
        Assert.Equal(room.RoomId, (await fr.Rooms.SelectedForAsync(p))!.RoomId);
    }

    [Fact]
    public async Task APeerCannotActForTheHomesOwnCards()
    {
        var (w, la, fr, tw) = Three();
        var room = la.Store.Create(Pilot(la, 1), "owner").Room!;
        await w.Pump(1);
        // Paris tries to make one of LA's own cards (LA's block) leave / join
        var victim = Pilot(la, 2);
        var r = await fr.Rooms.JoinAsync(room.Code, victim, "x");
        Assert.Equal(CustomRoomStatus.NotAllowed, r.Status);
        Assert.DoesNotContain(victim, la.Store.Get(room.Code)!.Members);
        // ... or one of Taipei's
        Assert.Equal(CustomRoomStatus.NotAllowed, (await fr.Rooms.JoinAsync(room.Code, Pilot(tw, 2), "y")).Status);
    }

    [Fact]
    public async Task UnknownCode_IsNotFound_AndLocalRoomsAreUntouched()
    {
        var (w, la, fr, tw) = Three();
        await w.Pump(1);
        Assert.Equal(CustomRoomStatus.NotFound, (await fr.Rooms.JoinAsync("ZZZZZZ", Pilot(fr, 1), "a")).Status);
        var own = fr.Store.Create(Pilot(fr, 1), "o").Room!;
        var j = await fr.Rooms.JoinAsync(own.Code, Pilot(fr, 2), "b");
        Assert.True(j.Ok);
        Assert.Equal(fr.S.Node.SelfId, j.Room!.HomeServerId);
    }
}
