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

    private static RelayHub Hub() => new(Secret, new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093));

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
}
