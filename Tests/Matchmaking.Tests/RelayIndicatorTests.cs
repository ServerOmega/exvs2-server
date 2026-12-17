using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using nue.protocol.mms;
using ServerInfinite.RelayFallback;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-12-09 relay indicator] Which players are connected through the relay: the room view's per-seat
/// "relayed" and "relaySlot", and the player list's "relayed". Absent means direct or unknown.</summary>
public class RelayIndicatorTests
{
    private const uint OneOnOne = 20;
    private static readonly byte[] Secret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static PlayerConn Wired() => new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 };
    private static readonly IPEndPoint Ep0 = new(IPAddress.Parse("203.0.113.1"), 50000), Ep1 = new(IPAddress.Parse("203.0.113.2"), 50001), Ep2 = new(IPAddress.Parse("203.0.113.3"), 50002);

    private static RelayHub Hub() => new(Secret, new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093)) { ForwardData = true };

    private static RelayMember M(int slot, uint node, string gip) =>
        new(slot, node, gip, 50000, "192.168.1." + (10 + slot), 48000, false, false);

    private static Dictionary<string, string> Kv(string grant) =>
        grant.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => !l.StartsWith("peer=")).Select(l => l.Split('=', 2)).ToDictionary(x => x[0], x => x[1]);

    private static ulong SessionOf(string grant) => ulong.Parse(Kv(grant)["session"], System.Globalization.NumberStyles.HexNumber);
    private static byte[] KeyOf(string grant) => Convert.FromHexString(Kv(grant)["key"]);

    [Fact]
    public void Hub_SaysWhichSeatsUseTheRelay_OnlyWhileTrafficIsRecent_AndNullWhenItCannotTell()
    {
        var h = Hub();
        Assert.True(h.EnsureHosted(5, new[] { M(0, 11, "203.0.113.1"), M(1, 12, "203.0.113.2"), M(2, 13, "203.0.113.3") }, 10));
        string g0 = h.GrantText(5, 11, 10)!, g1 = h.GrantText(5, 12, 10)!, g2 = h.GrantText(5, 13, 10)!;
        ulong s = SessionOf(g0);
        h.Handle(RelayWire.Build(RelayWire.Hello, 0, RelayWire.CtrlSlot, s, 1, default, KeyOf(g0)), Ep0, 11);
        h.Handle(RelayWire.Build(RelayWire.Hello, 1, RelayWire.CtrlSlot, s, 1, default, KeyOf(g1)), Ep1, 11);
        h.Handle(RelayWire.Build(RelayWire.Hello, 2, RelayWire.CtrlSlot, s, 1, default, KeyOf(g2)), Ep2, 11);

        Assert.Equal(0, h.SlotOf(5, 11)); Assert.Equal(2, h.SlotOf(5, 13)); Assert.Null(h.SlotOf(5, 99)); Assert.Null(h.SlotOf(6, 11));
        Assert.False(h.SeatUsesRelay(5, 11, 12));   // registered, but every pair is direct

        Assert.Single(h.Handle(RelayWire.Build(RelayWire.Data, 0, 1, s, 2, new byte[] { 1, 2 }, KeyOf(g0)), Ep0, 20));
        Assert.True(h.SeatUsesRelay(5, 11, 21));    // the sender
        Assert.True(h.SeatUsesRelay(5, 12, 21));    // the receiver
        Assert.False(h.SeatUsesRelay(5, 13, 21));   // a seat that only talks direct
        Assert.True(h.SeatUsesRelay(5, 11, 20 + RelayHub.RelayedLiveSeconds));
        Assert.False(h.SeatUsesRelay(5, 11, 20 + RelayHub.RelayedLiveSeconds + 1));   // the pair went quiet (direct again, or over)
        Assert.True(h.WasRelayed(5, 11));           // the bench's own record is unchanged
        Assert.Null(h.SeatUsesRelay(5, 99, 21));    // not a seat of this room
        Assert.Null(h.SeatUsesRelay(6, 11, 21));    // no session
    }

    [Fact]
    public void Hub_ARoomHostedElsewhere_IsUnknownHere_ButTheSlotIsKnown()
    {
        var host = Hub();
        Assert.True(host.EnsureHosted(9, new[] { M(0, 21, "203.0.113.1"), M(1, 22, "203.0.113.2") }, 10));
        var part = host.ExportFor(9, n => n == 22)!;
        var home = Hub();
        Assert.True(home.Adopt(9, part, 10));
        Assert.Equal(1, home.SlotOf(9, 22));
        Assert.Equal(0, home.SlotOf(9, 21));
        Assert.Null(home.SeatUsesRelay(9, 22, 11));   // the host carries the traffic, not this server
        Assert.Null(home.SeatUsesRelay(9, 21, 11));
    }

    [Fact]
    public void RoomView_AndPlayerList_MarkTheRelayedPlayers_AndDropTheMarkWhenTheRoomIsOver()
    {
        var w = new FedWorld();
        var la = w.Add("LA", 101, mmTweak: mm => mm.Relay = Hub());
        w.Start();
        var a = w.Enter(la, OneOnOne, Wired(), waited: 1);
        var b = w.Enter(la, OneOnOne, Wired(), waited: 0);
        var room = w.Room(la, a.Node)!;
        w.Room(la, b.Node);
        var ga = la.Mm.RelayGrantFor(a.Am, w.Now())!;
        var gb = la.Mm.RelayGrantFor(b.Am, w.Now())!;

        // direct so far: no mark, but both seats carry their slot so a Client can match its own hook's state
        var v0 = la.Mm.CurrentRoomOf(a.Am, w.Now())!;
        Assert.All(v0.Seats, s => Assert.False(s.Relayed));
        Assert.Equal(new int?[] { 0, 1 }, v0.Seats.Select(s => s.RelaySlot).OrderBy(x => x).ToArray());
        var json0 = JsonSerializer.Serialize(v0);
        Assert.DoesNotContain("\"relayed\"", json0);
        Assert.Contains("\"relaySlot\"", json0);

        var now = w.Now();
        var hub = la.Mm.Relay!;
        var s0 = SessionOf(ga.Grant);
        var slotA = int.Parse(Kv(ga.Grant)["slot"]); var slotB = int.Parse(Kv(gb.Grant)["slot"]);
        hub.Handle(RelayWire.Build(RelayWire.Hello, (byte)slotA, RelayWire.CtrlSlot, s0, 1, default, KeyOf(ga.Grant)), Ep0, now);
        hub.Handle(RelayWire.Build(RelayWire.Hello, (byte)slotB, RelayWire.CtrlSlot, s0, 1, default, KeyOf(gb.Grant)), Ep1, now);
        Assert.Single(hub.Handle(RelayWire.Build(RelayWire.Data, (byte)slotA, (byte)slotB, s0, 2, new byte[] { 9 }, KeyOf(ga.Grant)), Ep0, now));

        var va = la.Mm.CurrentRoomOf(a.Am, now)!;
        var vb = la.Mm.CurrentRoomOf(b.Am, now)!;
        Assert.All(va.Seats, s => Assert.True(s.Relayed));
        Assert.All(vb.Seats, s => Assert.True(s.Relayed));
        Assert.Equal(slotA, Assert.Single(va.Seats, s => s.You).RelaySlot);
        Assert.Equal(slotB, Assert.Single(vb.Seats, s => s.You).RelaySlot);
        Assert.Contains("\"relayed\":true", JsonSerializer.Serialize(va));

        var store = new PlayerPresenceStore();
        var list = store.Build(la.Mm.GetStatusCounts(now), la.Mm.GetLiveCabinets(now), now, 90, 200, "test", 5, DateTime.UtcNow);
        Assert.Equal(2, list.Players.Count(p => p.State == "inMatch"));
        Assert.All(list.Players.Where(p => p.State == "inMatch"), p => Assert.True(p.Relayed));
        var listJson = JsonSerializer.Serialize(list);
        Assert.Contains("\"relayed\":true", listJson);
        Assert.DoesNotContain("203.0.113.", listJson);   // no addresses, ids or keys: a flag only

        // the pair goes quiet (or the match ends): the mark is gone everywhere, and the list leaves the field out
        var later = now + RelayHub.RelayedLiveSeconds + 1;
        Assert.All(la.Mm.CurrentRoomOf(a.Am, later)!.Seats, s => Assert.False(s.Relayed));
        var list2 = store.Build(la.Mm.GetStatusCounts(later), la.Mm.GetLiveCabinets(later), later, 90, 200, "test", 5, DateTime.UtcNow);
        Assert.All(list2.Players, p => Assert.Null(p.Relayed));
        Assert.DoesNotContain("\"relayed\"", JsonSerializer.Serialize(list2));
    }

    [Fact]
    public void RelayOff_NothingIsMarked_AndNothingNewIsSent()
    {
        var w = new FedWorld();
        var la = w.Add("LA", 101);
        w.Start();
        var a = w.Enter(la, OneOnOne, Wired(), waited: 1);
        w.Enter(la, OneOnOne, Wired(), waited: 0);
        Assert.NotNull(w.Room(la, a.Node));
        var v = la.Mm.CurrentRoomOf(a.Am, w.Now())!;
        Assert.All(v.Seats, s => { Assert.False(s.Relayed); Assert.Null(s.RelaySlot); });
        var json = JsonSerializer.Serialize(v);
        Assert.DoesNotContain("relayed", json);
        Assert.DoesNotContain("relaySlot", json);
        var list = new PlayerPresenceStore().Build(la.Mm.GetStatusCounts(w.Now()), la.Mm.GetLiveCabinets(w.Now()), w.Now(), 90, 200, "test", 5, DateTime.UtcNow);
        Assert.DoesNotContain("relayed", JsonSerializer.Serialize(list));
    }

    // ---------------- cabs' own relay reports ----------------

    private static JsonObject Rep(string sk, params int[] slots) =>
        new() { ["sk"] = sk, ["kind"] = "relay", ["slots"] = new JsonArray(slots.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()) };

    private static async Task<(FedWorld W, FedServer La, FedServer Fr, uint A, uint B, uint Room, CurrentSeatView SeatA, CurrentSeatView SeatB)> TwoHomes()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101, mmTweak: mm => mm.Relay = Hub());
        var fr = w.Add("fr", 202, mmTweak: mm => mm.Relay = new RelayHub(Secret, new IPEndPoint(IPAddress.Parse("198.51.100.2"), 28093)) { ForwardData = true });
        w.Start();
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(4);
        var room = w.Room(la, a.Node)!;
        Assert.NotNull(w.Room(fr, b.Node));
        var v = la.Mm.CurrentRoomOf(a.Am, w.Now())!;
        var sa = Assert.Single(v.Seats, s => s.You);
        var sb = Assert.Single(v.Seats, s => !s.You);
        return (w, la, fr, a.Am, b.Am, room.RoomId, sa, sb);
    }

    [Fact]
    public void ACabsReport_MarksItAndItsRelayedPeer_ExpiresAfterTenSeconds_AndAnEmptyOneClearsAtOnce()
    {
        var w = new FedWorld();
        var la = w.Add("LA", 101, mmTweak: mm => mm.Relay = Hub());
        w.Start();
        var a = w.Enter(la, OneOnOne, Wired(), waited: 1);
        var b = w.Enter(la, OneOnOne, Wired(), waited: 0);
        var room = w.Room(la, a.Node)!;
        w.Room(la, b.Node);
        var v0 = la.Mm.CurrentRoomOf(a.Am, w.Now())!;
        var seatA = Assert.Single(v0.Seats, s => s.You); var seatB = Assert.Single(v0.Seats, s => !s.You);
        Assert.All(v0.Seats, s => Assert.False(s.Relayed));

        // A's Client: "this cab reaches the seat in slot B through the relay"
        la.Mm.NoteRoomLive(room.RoomId, new[] { Rep(seatA.SerialKey!, seatB.RelaySlot!.Value) }, w.Now());
        var v1 = la.Mm.CurrentRoomOf(b.Am, w.Now())!;
        Assert.All(v1.Seats, s => Assert.True(s.Relayed));
        var store = new PlayerPresenceStore();
        var list = store.Build(la.Mm.GetStatusCounts(w.Now()), la.Mm.GetLiveCabinets(w.Now()), w.Now(), 90, 200, "test", 5, DateTime.UtcNow);
        Assert.All(list.Players.Where(p => p.State == "inMatch"), p => Assert.True(p.Relayed));

        // a report is good for the freshness window only
        w.Offset += 9;
        Assert.All(la.Mm.CurrentRoomOf(a.Am, w.Now())!.Seats, s => Assert.True(s.Relayed));
        w.Offset += 2;
        Assert.All(la.Mm.CurrentRoomOf(a.Am, w.Now())!.Seats, s => Assert.False(s.Relayed));

        // a new report, then an empty one: the peer is direct again right away
        la.Mm.NoteRoomLive(room.RoomId, new[] { Rep(seatA.SerialKey!, seatB.RelaySlot.Value) }, w.Now());
        Assert.All(la.Mm.CurrentRoomOf(a.Am, w.Now())!.Seats, s => Assert.True(s.Relayed));
        la.Mm.NoteRoomLive(room.RoomId, new[] { Rep(seatA.SerialKey!) }, w.Now());
        Assert.All(la.Mm.CurrentRoomOf(a.Am, w.Now())!.Seats, s => Assert.False(s.Relayed));
        var list2 = store.Build(la.Mm.GetStatusCounts(w.Now()), la.Mm.GetLiveCabinets(w.Now()), w.Now(), 90, 200, "test", 5, DateTime.UtcNow);
        Assert.All(list2.Players, p => Assert.Null(p.Relayed));
    }

    [Fact]
    public async Task ASpoofedReport_AboutASeatTheReporterDoesntOwn_IsIgnored()
    {
        var (w, la, fr, a, b, room, seatA, seatB) = await TwoHomes();
        var skA = seatA.SerialKey!; var skB = seatB.SerialKey!;
        var slotA = seatA.RelaySlot!.Value; var slotB = seatB.RelaySlot!.Value;

        // LA's Client claims B's cab (homed on the other server), and a key that isn't a seat at all: both dropped
        la.Mm.NoteRoomLive(room, new[] { Rep(skB, slotA), Rep("0123456789abcdef", slotA), Rep("zz", slotA) }, w.Now());
        // the other server's Client claims A's cab (homed on LA)
        fr.Mm.NoteRoomLive(room, new[] { Rep(skA, slotB) }, w.Now());
        await w.Pump(3);
        Assert.All(la.Mm.CurrentRoomOf(a, w.Now())!.Seats, s => Assert.False(s.Relayed));
        Assert.All(fr.Mm.CurrentRoomOf(b, w.Now())!.Seats, s => Assert.False(s.Relayed));

        // a peer server may not speak for a seat homed here either
        Assert.True(la.Mm.ApplyPeerRoomData(fr.Mm.FedSelfId!, 0, room, Array.Empty<string>(), Array.Empty<JsonObject>(), new[] { Rep(skA, slotB) }, w.Now()));
        Assert.All(la.Mm.CurrentRoomOf(a, w.Now())!.Seats, s => Assert.False(s.Relayed));
        // nor may a stranger server send room data at all
        Assert.False(la.Mm.ApplyPeerRoomData("nobody", 0, room, Array.Empty<string>(), Array.Empty<JsonObject>(), new[] { Rep(skB, slotA) }, w.Now()));
    }

    [Fact]
    public async Task ACrossServerRoom_ShowsTheChipOnBothServers_ForCabsReportedByTheirOwnHome()
    {
        var (w, la, fr, a, b, room, seatA, seatB) = await TwoHomes();
        // B's Client (on the other server) says B reaches A (slot of A) through the relay
        fr.Mm.NoteRoomLive(room, new[] { Rep(seatB.SerialKey!, seatA.RelaySlot!.Value) }, w.Now());
        await w.Pump(3);
        var onLa = la.Mm.CurrentRoomOf(a, w.Now())!;
        Assert.All(onLa.Seats, s => Assert.True(s.Relayed));      // LA never saw B's traffic itself, yet shows both
        var onFr = fr.Mm.CurrentRoomOf(b, w.Now())!;
        Assert.All(onFr.Seats, s => Assert.True(s.Relayed));
        // and LA's player list marks its own player in that match
        var store = new PlayerPresenceStore();
        var list = store.Build(la.Mm.GetStatusCounts(w.Now()), la.Mm.GetLiveCabinets(w.Now()), w.Now(), 90, 200, "test", 5, DateTime.UtcNow);
        Assert.True(Assert.Single(list.Players, p => p.State == "inMatch").Relayed);

        // the mark follows the same freshness window on the server that never had the report directly
        w.Offset += 12;
        Assert.All(la.Mm.CurrentRoomOf(a, w.Now())!.Seats, s => Assert.False(s.Relayed));
    }

    [Fact]
    public async Task OlderPeersAndCleanups_NoRelayReportsMeansNothingNewOnTheWire()
    {
        // a relay report is cleaned to slot numbers only; junk is dropped
        var c = Matchmaker.CleanSharedLive(new JsonObject
        {
            ["sk"] = "0123456789abcdef", ["kind"] = "relay", ["ip"] = "198.51.100.9", ["serial"] = "X",
            ["slots"] = new JsonArray(3, 3, 1, 9, -1, "x", 2.5, 7),
        })!;
        Assert.Equal("[1,3,7]", c["slots"]!.ToJsonString());
        Assert.Null(c["ip"]); Assert.Null(c["serial"]);
        Assert.Equal("[]", Matchmaker.CleanSharedLive(new JsonObject { ["sk"] = "0123456789abcdef", ["kind"] = "relay" })!["slots"]!.ToJsonString());
        Assert.Null(Matchmaker.CleanSharedLive(new JsonObject { ["kind"] = "relay", ["slots"] = new JsonArray(1) }));        // no seat key
        // older numbers and pings are cleaned as before
        Assert.Equal(5, (int)Matchmaker.CleanSharedLive(new JsonObject { ["sk"] = "0123456789abcdef", ["delay"] = 5 })!["delay"]!);
        Assert.NotNull(Matchmaker.CleanSharedLive(new JsonObject { ["sk"] = "0123456789abcdef", ["kind"] = "ping", ["rttMs"] = 30 }));

        // two servers, one with a Client that sends no relay data (an older Client): nothing is marked and nothing new is sent
        var (w, la, fr, a, b, room, seatA, seatB) = await TwoHomes();
        fr.Mm.NoteRoomLive(room, new[] { new JsonObject { ["sk"] = seatB.SerialKey!, ["delay"] = 4, ["stallFrames"] = 2 } }, w.Now());
        await w.Pump(3);
        var v = la.Mm.CurrentRoomOf(a, w.Now())!;
        Assert.All(v.Seats, s => Assert.False(s.Relayed));
        Assert.Equal(4, (int)Assert.Single(v.Seats, s => !s.You).Live!["delay"]!);   // the older live numbers still arrive
        Assert.DoesNotContain("\"relayed\"", System.Text.Json.JsonSerializer.Serialize(v));

        // a relay entry reaching a relay-less server (older, or relay off) is kept harmlessly and marks nobody
        var noRelay = new FedWorld();
        var x = noRelay.Add("X", 505);
        noRelay.Start();
        var p1 = noRelay.Enter(x, OneOnOne, Wired(), waited: 1); var p2 = noRelay.Enter(x, OneOnOne, Wired(), waited: 0);
        var r2 = noRelay.Room(x, p1.Node)!; noRelay.Room(x, p2.Node);
        var s1 = Assert.Single(x.Mm.CurrentRoomOf(p1.Am, noRelay.Now())!.Seats, s => s.You);
        x.Mm.NoteRoomLive(r2.RoomId, new[] { Rep(s1.SerialKey!, 0, 1) }, noRelay.Now());
        Assert.All(x.Mm.CurrentRoomOf(p1.Am, noRelay.Now())!.Seats.Where(s => s.You), s => Assert.True(s.Relayed));   // the reporting cab itself
        Assert.All(x.Mm.CurrentRoomOf(p1.Am, noRelay.Now())!.Seats.Where(s => !s.You), s => Assert.False(s.Relayed)); // no slots known without a relay session
    }
}
