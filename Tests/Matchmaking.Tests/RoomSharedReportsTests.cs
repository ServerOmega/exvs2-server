using System.Text.Json.Nodes;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-12-06 room data] Clients share their own players' post-match reports and live numbers; every server of
/// the room shows them to its own Clients, also after the room is over.</summary>
public class RoomSharedReportsTests
{
    private const uint OneOnOne = 20;

    private static long N(JsonNode? n) => long.Parse(n!.ToJsonString());
    private static PlayerConn Wired() => new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 };
    private static SeatProfile Pub(string name) => new(name, false, 1101, 3, 4, "unknown");

    private static (FedWorld W, Dictionary<uint, SeatProfile> LaP, Dictionary<uint, SeatProfile> TpP, FedServer La, FedServer Tp) World()
    {
        var w = new FedWorld();
        var laP = new Dictionary<uint, SeatProfile>();
        var tpP = new Dictionary<uint, SeatProfile>();
        var la = w.Add("LA", 101, mmTweak: mm => mm.ProfileOf = (am, _) => laP.TryGetValue(am, out var p) ? p : null);
        var tp = w.Add("TP", 303, mmTweak: mm => mm.ProfileOf = (am, _) => tpP.TryGetValue(am, out var p) ? p : null);
        w.Start();
        w.Latency(la, tp, 10);
        return (w, laP, tpP, la, tp);
    }

    private static JsonObject Report(string pk, string? toSk = null) => new()
    {
        ["pk"] = pk, ["revenge"] = 0, ["playedAt"] = 1_796_000_000L, ["suitId"] = 334, ["suitName"] = "Suit name", ["win"] = false,
        ["foePks"] = new JsonArray("0123456789abcdef"),
        ["battle"] = new JsonObject { ["score"] = 1234, ["rank"] = 2, ["downed"] = 2, ["kills"] = 1, ["givenDamage"] = 900, ["takenDamage"] = 1500,
            ["bestCombo"] = 250, ["overheats"] = 3, ["overlimit"] = true, ["oneOnOne"] = false, ["burstType"] = 1, ["feats"] = new JsonArray("Great win", "made up") },
        ["net"] = new JsonObject { ["inputDelay"] = 4, ["startDelay"] = 3, ["stalls"] = 2, ["stallFrames"] = 12, ["delaySource"] = "hook", ["delayLabel"] = "Adaptive 3–5f" },
        ["links"] = toSk is null ? new JsonArray() : new JsonArray(new JsonObject { ["toSk"] = toSk, ["rtt"] = 168, ["maxRtt"] = 219, ["lossPercent"] = 0.5 }),
        ["pilotId"] = 12345, ["serial"] = "should-not-pass", ["ip"] = "198.51.100.1",
    };

    [Fact]
    public void Whitelist_keeps_numbers_and_keys_only()
    {
        var c = Matchmaker.CleanSharedReport(Report("00112233445566aa", "8899aabbccddeeff"))!;
        Assert.Null(c["pilotId"]); Assert.Null(c["serial"]); Assert.Null(c["ip"]);
        Assert.Equal(1234, N(c["battle"]!["score"]!));
        Assert.Single((JsonArray)c["battle"]!["feats"]!);   // only known feat words
        Assert.Equal(168, N(c["links"]![0]!["rtt"]!));
        Assert.Null(Matchmaker.CleanSharedReport(new JsonObject { ["pk"] = "not-a-key" }));
        Assert.Null(Matchmaker.CleanSharedLive(new JsonObject { ["sk"] = "8899aabbccddeeff", ["kind"] = "ping" }));   // a ping needs an rtt
    }

    [Fact]
    public async Task A_report_shared_on_one_server_shows_on_the_other_and_outlives_the_room()
    {
        var (w, laP, tpP, la, tp) = World();
        var a = w.Enter(la, OneOnOne, Wired()); laP[a.Am] = Pub("A");
        var b = w.Enter(tp, OneOnOne, Wired()); tpP[b.Am] = Pub("B");
        await w.Pump(4);
        var ra = w.Room(la, a.Node)!; var rb = w.Room(tp, b.Node)!;
        Assert.Equal(ra.RoomId, rb.RoomId);
        var pkA = Matchmaker.SeatPilotKey(ra.RoomId, a.Am);
        var pkB = Matchmaker.SeatPilotKey(ra.RoomId, b.Am);
        var vb = tp.Mm.CurrentRoomOf(b.Am, w.Now())!;
        var skA = Assert.Single(vb.Seats, s => s.PilotKey == pkA).SerialKey!;

        // the reporter must be a seat, and may only report its own seat
        Assert.False(tp.Mm.NoteRoomReport(ra.RoomId, "0123456789abcdef", Report("0123456789abcdef"), w.Now()));
        Assert.False(tp.Mm.NoteRoomReport(ra.RoomId, pkB, Report(pkA), w.Now()));
        Assert.True(tp.Mm.NoteRoomReport(ra.RoomId, pkB, Report(pkB, skA), w.Now()));
        await w.Pump(2);

        var seatB = Assert.Single(la.Mm.CurrentRoomOf(a.Am, w.Now())!.Seats, s => s.PilotKey == pkB);
        Assert.NotNull(seatB.Shared);
        Assert.Equal(1500, N(seatB.Shared!["battle"]!["takenDamage"]!));
        Assert.Equal(4, N(seatB.Shared!["net"]!["inputDelay"]!));
        Assert.Equal(skA, (string?)seatB.Shared!["links"]![0]!["toSk"]);

        // A searches again: the room is over here, the reports stay for A's Client
        var again = new nue.protocol.mms.Request.EntryMatching
        {
            ApplyId = 2, Myclient = FedWorld.Cl(a.Node), MatchingTimeout = 600, Myplayer = new nue.protocol.mms.Player { BanapassportAmId = a.Am },
            World = new nue.protocol.mms.World { MuchaGameId = "GIB1", Version = 1, WorldId = OneOnOne },
        };
        la.Mm.Entry(again, w.Now());
        var reports = la.Mm.RoomReportsFor(ra.RoomId, pkA, w.Now());
        Assert.NotNull(reports);
        Assert.Equal(pkB, (string?)Assert.Single(reports!)["pk"]);
        Assert.Null(la.Mm.RoomReportsFor(ra.RoomId, "0123456789abcdef", w.Now()));   // not a seat of that room
    }

    [Fact]
    public async Task Live_delay_stalls_and_cab_to_cab_ping_reach_the_other_server()
    {
        var (w, laP, tpP, la, tp) = World();
        var a = w.Enter(la, OneOnOne, Wired()); laP[a.Am] = Pub("A");
        var b = w.Enter(tp, OneOnOne, Wired()); tpP[b.Am] = Pub("B");
        await w.Pump(4);
        var room = w.Room(la, a.Node)!;
        var pkA = Matchmaker.SeatPilotKey(room.RoomId, a.Am);
        var pkB = Matchmaker.SeatPilotKey(room.RoomId, b.Am);
        var vb = tp.Mm.CurrentRoomOf(b.Am, w.Now())!;
        var skA = Assert.Single(vb.Seats, s => s.PilotKey == pkA).SerialKey!;
        var skB = Assert.Single(vb.Seats, s => s.PilotKey == pkB).SerialKey!;

        // B's Client: its own cab's delay / stalls, and the ping it measures towards A
        tp.Mm.NoteRoomLive(room.RoomId, new[] { new JsonObject { ["sk"] = skB, ["delay"] = 5, ["stallEvents"] = 1, ["stallFrames"] = 7 } }, w.Now());
        tp.Mm.NoteRoomPings(room.RoomId, new[] { (skA, 104, (int?)130) }, w.Now());
        await w.Pump(2);

        var v = la.Mm.CurrentRoomOf(a.Am, w.Now())!;
        var seatB = Assert.Single(v.Seats, s => s.PilotKey == pkB);
        Assert.Equal(5, N(seatB.Live!["delay"]!));
        Assert.Equal(7, N(seatB.Live!["stallFrames"]!));
        var seatA = Assert.Single(v.Seats, s => s.PilotKey == pkA);
        Assert.Equal(104, seatA.PingMs);   // what the other Client measured towards A, cab to cab
        Assert.Equal("game", seatA.PingSource);

        // stale after the live window
        w.Offset += 30;
        Assert.Null(Assert.Single(la.Mm.CurrentRoomOf(a.Am, w.Now())!.Seats, s => s.PilotKey == pkB).Live);
    }

    [Fact]
    public void Suit_names_come_from_the_servers_web_data()
    {
        var d = SuitNameCatalog.Parse("\uFEFF[{\"Id\":0,\"Value\":\"-\"},{\"Id\":334,\"Value\":\"Suit A\"},{\"Id\":335,\"Value\":\"\"}]");
        Assert.Equal("Suit A", Assert.Single(d).Value);
    }
}
