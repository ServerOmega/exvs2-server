using System.Net;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.RelayFallback;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-12-10] Two-human online-tag pairing rooms are no failed rooms; a cab whose hook never registers at the relay while the
/// other seats do has no relay support (dropped like a no-show, kept out of rooms that need the relay, its Client told); the team-up
/// status words of the presence reply.</summary>
public class RelaySupportAndPairRoomTests
{
    private const uint Mix = 23;
    private uint _node = 8000;
    private static readonly byte[] Secret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static string Hex(char c) => new(c, 64);

    private static Client Cl(uint node, string loc, string? globalIp = null, bool hard = false)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"P{node}", LocId = loc, PrefCode = 13, GlobalIpaddress = globalIp ?? $"203.0.113.{node % 250}", GlobalPort = 50000,
            LocalIpaddress = $"192.168.1.{node % 250}", LocalPort = 48000,
            NatMappingType = hard ? NatMappingType.NmAddressAndPortDependent : NatMappingType.NmEndpointIndependent,
            NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private Request.EntryMatching Solo(uint world = Mix, uint? node = null, uint? am = null, long attr2 = 0, string? globalIp = null, uint apply = 1, bool hard = false)
    {
        var me = node ?? ++_node;
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cl(me, $"L{me}", globalIp, hard), MatchingTimeout = 150, Myplayer = new Player { BanapassportAmId = am ?? me },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = attr2 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        return e;
    }

    private Request.EntryMatching Tag(uint pilot, uint partner, uint apply = 1) =>
        Solo(Matchmaker.OnlineTagWorld, node: pilot + 100, am: pilot, attr2: Math.Min(pilot, partner), apply: apply);

    private static uint N(Request.EntryMatching e) => e.Myclient.NodeId;

    // ---------------- (a) pair rooms are no failed rooms ----------------

    private static Matchmaker Bench(List<string> log) => new(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1)
    {
        StaleAfter = 1e6, NoCpuPartner = true, RoomEndLog = true, Log = log.Add,
        BenchSeconds = 600, BenchStrikes = 3, BenchWindowSeconds = 1800, RoomFailSeconds = 60, LogRoomFailNet = true,
    };

    [Fact]
    public void A_pair_room_that_both_cabs_leave_within_a_minute_is_no_failed_room_and_never_benches_anyone()
    {
        var log = new List<string>();
        var mm = Bench(log);
        double t = 0;
        for (var i = 0; i < 5; i++)
        {
            t += 100;
            var a = Tag(20, 10, apply: (uint)i * 2 + 1);
            var b = Tag(10, 20, apply: (uint)i * 2 + 1);
            Assert.Equal(ErrorCode.Success, mm.Entry(a, t));
            Assert.Equal(ErrorCode.Success, mm.Entry(b, t));
            var room = mm.Check(N(a), t + 1).Room;
            Assert.NotNull(room);
            Assert.Equal(2, room!.Clients.Count);
            mm.Check(N(b), t + 1);
            // they go back to the mode select 20 s later (the pair found no opponents in time) and search again
            t += 20;
            mm.Cancel(N(a), t);
            mm.Cancel(N(b), t);
        }
        Assert.DoesNotContain(log, l => l.StartsWith("ROOM-FAIL"));
        Assert.DoesNotContain(log, l => l.StartsWith("BENCH"));
        Assert.Equal(0, mm.BenchCount);
    }

    [Fact]
    public void A_four_human_room_with_the_same_early_leaves_is_still_a_failed_room()
    {
        var log = new List<string>();
        var mm = Bench(log);
        var es = Enumerable.Range(0, 4).Select(_ => Solo()).ToList();
        foreach (var e in es) mm.Entry(e, 100);
        foreach (var e in es) Assert.NotNull(mm.Check(N(e), 101).Room);
        foreach (var e in es) mm.Check(N(e), 102);
        // two cabs search again 30 s later: the room failed
        foreach (var e in es.Take(2)) { e.ApplyId = 2; mm.Entry(e, 130); }
        Assert.Contains(log, l => l.StartsWith("ROOM-FAIL"));
    }

    // ---------------- (b) relay support ----------------

    private static RelayMember M(int slot, uint node) => new(slot, node, $"203.0.113.{node % 250}", 50000, $"192.168.1.{node % 250}", 48000, false, false);
    private static ulong SessionOf(string g) => ulong.Parse(g.Split('\n').First(l => l.StartsWith("session=")).Split('=')[1], System.Globalization.NumberStyles.HexNumber);
    private static byte[] KeyOf(string g) => Convert.FromHexString(g.Split('\n').First(l => l.StartsWith("key=")).Split('=')[1]);
    private static IPEndPoint Ep(int seat) => new(IPAddress.Parse("203.0.113." + (seat + 1)), 1000 + seat);
    private static void Hello(RelayHub h, uint room, uint node, int slot, double t)
    {
        var g = h.GrantText(room, node, t)!;
        h.Handle(RelayWire.Build(RelayWire.Hello, slot, RelayWire.CtrlSlot, SessionOf(g), 1, new byte[] { 0 }, KeyOf(g)), Ep(slot), t);
    }
    private static RelayHub Hub() => new(Secret, new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093));

    private static Matchmaker Relayed(List<string> log, double remember = 900) => new(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1)
    {
        StaleAfter = 1e6, NoCpuPartner = true, RoomEndLog = true, Log = log.Add, NoShowSeatSeconds = 0, NoShowRelaySeconds = 20,
        RelayUnsupportedRememberSeconds = remember, BenchSeconds = 15, BenchStrikes = 3, BenchWindowSeconds = 1800, RoomFailSeconds = 60,
    };

    /// <summary>Four solos get a room, three register at the relay, the fourth never does; the room is judged at 21 s.</summary>
    private (Matchmaker Mm, RelayHub Hub, List<Request.EntryMatching> Es, uint Room) Dropped(List<string> log, bool hard = false, double remember = 900,
        Action<Matchmaker>? tweak = null)
    {
        var mm = Relayed(log, remember);
        tweak?.Invoke(mm);
        var hub = Hub();
        mm.Relay = hub;
        var es = Enumerable.Range(0, 3).Select(_ => Solo(hard: hard)).ToList();
        es.Add(Solo(hard: hard));
        foreach (var e in es) mm.Entry(e, 0);
        uint roomId = 0;
        foreach (var e in es)
        {
            var r = mm.Check(N(e), 1).Room;
            Assert.True(r != null, "no room for " + N(e) + "\n" + string.Join("\n", log));
            roomId = r!.RoomId;
        }
        var room = mm.Check(N(es[0]), 1).Room!;
        foreach (var e in es.Take(3)) Hello(hub, roomId, N(e), room.Clients.ToList().FindIndex(c => c.Client.NodeId == N(e)), 3);
        mm.Check(N(es[0]), 19);
        Assert.DoesNotContain(log, l => l.StartsWith("NO-SHOW room="));
        mm.Check(N(es[0]), 21);   // any call sweeps
        return (mm, hub, es, roomId);
    }

    [Fact]
    public void A_hook_that_never_registered_while_every_other_seat_did_is_a_no_show_a_strike_and_is_marked()
    {
        var log = new List<string>();
        var (mm, _, es, roomId) = Dropped(log);
        var ghost = es[3];
        var line = Assert.Single(log, l => l.StartsWith($"NO-SHOW room={roomId}"));
        Assert.Contains($"seats=[{N(ghost)}]", line);
        Assert.Contains("no relay support", line);
        Assert.Single(log, l => l.StartsWith("RELAY-SUPPORT cab="));
        Assert.Equal(1, mm.RelayUnsupportedCount);
        // one strike for that cab only (a run of 1: not benched yet)
        Assert.DoesNotContain(log, l => l.StartsWith("BENCH add"));
        // its Client is told; the others' are not
        Assert.True(mm.UpdateNeeded((uint)ghost.Myplayer.BanapassportAmId, 22));
        foreach (var e in es.Take(3)) Assert.False(mm.UpdateNeeded((uint)e.Myplayer.BanapassportAmId, 22));
    }

    [Fact]
    public void Three_of_these_in_a_row_hold_the_cab_for_the_bench_time_only()
    {
        var log = new List<string>();
        var mm = Relayed(log);
        var hub = Hub();
        mm.Relay = hub;
        var ghost = Solo();
        double t = 0;
        for (var round = 0; round < 3; round++)
        {
            t += 100;
            var three = Enumerable.Range(0, 3).Select(_ => Solo()).ToList();
            var all = three.Append(ghost).ToList();
            foreach (var e in all) { e.ApplyId = (uint)round + 1; mm.Entry(e, t); }
            Matchmaker.Room? room = null;
            foreach (var e in all) room = mm.Check(N(e), t + 1).Room ?? room;
            Assert.NotNull(room);
            foreach (var e in three) Hello(hub, room!.RoomId, N(e), room.Clients.ToList().FindIndex(c => c.Client.NodeId == N(e)), t + 3);
            mm.Check(N(three[0]), t + 21);
            foreach (var e in all) mm.Cancel(N(e), t + 22);
        }
        Assert.Equal(3, log.Count(l => l.StartsWith("NO-SHOW room=")));
        var add = Assert.Single(log, l => l.StartsWith("BENCH add"));
        Assert.Contains("held out of matching for 15s", add);   // a short hold: no long wait
    }

    [Fact]
    public void A_hook_that_used_the_relay_before_keeps_the_old_rule_and_is_not_marked()
    {
        var log = new List<string>();
        var mm = Relayed(log);
        var hub = Hub();
        mm.Relay = hub;
        var es = Enumerable.Range(0, 4).Select(_ => Solo()).ToList();
        Assert.True(hub.EnsureHosted(900, new[] { M(0, N(es[3])), M(1, 1) }, 0));
        Hello(hub, 900, N(es[3]), 0, 0);
        foreach (var e in es) mm.Entry(e, 0);
        uint roomId = 0;
        foreach (var e in es) roomId = mm.Check(N(e), 1).Room!.RoomId;
        var room = mm.Check(N(es[0]), 1).Room!;
        foreach (var e in es.Take(3)) Hello(hub, roomId, N(e), room.Clients.ToList().FindIndex(c => c.Client.NodeId == N(e)), 3);
        mm.Entry(Solo(), 21);
        Assert.Contains(log, l => l.StartsWith($"NO-SHOW room={roomId}") && l.Contains("has used the relay before"));
        Assert.Equal(0, mm.RelayUnsupportedCount);
        Assert.False(mm.UpdateNeeded((uint)es[3].Myplayer.BanapassportAmId, 22));
    }

    [Fact]
    public void Two_missing_seats_are_not_enough_to_name_the_one_without_relay_support()
    {
        var log = new List<string>();
        var mm = Relayed(log);
        var hub = Hub();
        mm.Relay = hub;
        var es = Enumerable.Range(0, 4).Select(_ => Solo()).ToList();
        foreach (var e in es) mm.Entry(e, 0);
        uint roomId = 0;
        foreach (var e in es) roomId = mm.Check(N(e), 1).Room!.RoomId;
        var room = mm.Check(N(es[0]), 1).Room!;
        foreach (var e in es.Take(2)) Hello(hub, roomId, N(e), room.Clients.ToList().FindIndex(c => c.Client.NodeId == N(e)), 3);
        mm.Entry(Solo(), 21);
        Assert.DoesNotContain(log, l => l.StartsWith("NO-SHOW room="));
        Assert.Equal(0, mm.RelayUnsupportedCount);
    }

    [Fact]
    public void Off_by_default_in_code_and_on_in_config_and_zero_keeps_the_old_rule()
    {
        Assert.Equal(0, new Matchmaker().RelayUnsupportedRememberSeconds);
        Assert.Equal(900, new OnlineMatchingConfigurations().RelayUnsupportedRememberSeconds);
        var log = new List<string>();
        var (mm, _, es, _) = Dropped(log, remember: 0);
        Assert.DoesNotContain(log, l => l.StartsWith("NO-SHOW room="));
        Assert.False(mm.UpdateNeeded((uint)es[3].Myplayer.BanapassportAmId, 22));
    }

    [Fact]
    public void A_marked_cab_still_plays_rooms_where_nobody_needs_the_relay()
    {
        var log = new List<string>();
        var (mm, _, es, _) = Dropped(log);
        // the four search again: everybody reaches everybody directly (public addresses), so the marked cab is matched as usual
        foreach (var e in es) { e.ApplyId = 2; mm.Entry(e, 23); }
        Assert.NotNull(mm.Check(N(es[0]), 24).Room);
        Assert.Contains(es[3].Myclient.NodeId, mm.Check(N(es[0]), 24).Room!.Clients.Select(c => c.Client.NodeId));
    }

    [Fact]
    public void A_marked_cab_that_the_relay_would_have_to_carry_is_kept_out_of_the_room_and_the_others_match_without_it()
    {
        var log = new List<string>();
        var (mm, _, es, _) = Dropped(log, hard: true);   // every cab behind a port-changing NAT: every pair starts on the relay
        foreach (var e in es) { e.ApplyId = 2; mm.Entry(e, 23); }
        Assert.Null(mm.Check(N(es[0]), 24).Room);   // three humans + the marked cab: no room (it is not filled with a CPU)
        var fourth = Solo(hard: true);
        mm.Entry(fourth, 25);
        var room = mm.Check(N(es[0]), 26).Room;
        Assert.NotNull(room);
        var ids = room!.Clients.Select(c => c.Client.NodeId).ToHashSet();
        Assert.DoesNotContain(N(es[3]), ids);
        Assert.Contains(N(fourth), ids);
        // it is still searching (no hold): it keeps polling
        Assert.Null(mm.Check(N(es[3]), 27).Room);
    }

    [Fact]
    public void The_mark_ends_when_the_hook_registers_when_the_hook_build_changes_and_after_the_time()
    {
        // 1) it registers in a later room
        var log = new List<string>();
        var (mm, hub, es, _) = Dropped(log);
        var am = (uint)es[3].Myplayer.BanapassportAmId;
        Assert.True(mm.UpdateNeeded(am, 22));
        foreach (var e in es) { e.ApplyId = 2; mm.Entry(e, 23); }
        var room = mm.Check(N(es[0]), 24).Room!;
        foreach (var e in es) mm.Check(N(e), 25);
        foreach (var e in es) Hello(hub, room.RoomId, N(e), room.Clients.ToList().FindIndex(c => c.Client.NodeId == N(e)), 26);
        mm.Check(N(es[0]), 45);   // 21 s after the room was made: the sweep sees all four registered
        Assert.False(mm.UpdateNeeded(am, 46));

        // 2) a new hook build
        var log2 = new List<string>();
        var keys = new Dictionary<uint, string>();
        var (mm2, _, es2, _) = Dropped(log2, tweak: m => m.HookKeyOf = a => keys.GetValueOrDefault(a, ""));
        var am2 = (uint)es2[3].Myplayer.BanapassportAmId;
        Assert.True(mm2.UpdateNeeded(am2, 22));
        keys[am2] = Hex('a');
        Assert.True(mm2.UpdateNeeded(am2, 23));   // the key was unknown when it was marked: nothing to compare with yet
        var log3 = new List<string>();
        var keys3 = new Dictionary<uint, string>();
        var mm3 = Relayed(log3);
        mm3.HookKeyOf = a => keys3.GetValueOrDefault(a, "");
        var hub3 = Hub(); mm3.Relay = hub3;
        var es3 = Enumerable.Range(0, 4).Select(_ => Solo()).ToList();
        keys3[(uint)es3[3].Myplayer.BanapassportAmId] = Hex('a');
        foreach (var e in es3) mm3.Entry(e, 0);
        uint rid = 0; foreach (var e in es3) rid = mm3.Check(N(e), 1).Room!.RoomId;
        var r3 = mm3.Check(N(es3[0]), 1).Room!;
        foreach (var e in es3.Take(3)) Hello(hub3, rid, N(e), r3.Clients.ToList().FindIndex(c => c.Client.NodeId == N(e)), 3);
        mm3.Entry(Solo(), 21);
        var am3 = (uint)es3[3].Myplayer.BanapassportAmId;
        Assert.True(mm3.UpdateNeeded(am3, 22));
        keys3[am3] = Hex('b');                     // the Client updated the hook
        Assert.False(mm3.UpdateNeeded(am3, 23));

        // 3) the time is up
        var log4 = new List<string>();
        var (mm4, _, es4, _) = Dropped(log4);
        var am4 = (uint)es4[3].Myplayer.BanapassportAmId;
        Assert.True(mm4.UpdateNeeded(am4, 21 + 899));
        Assert.False(mm4.UpdateNeeded(am4, 21 + 901));
    }

    // ---------------- (c) team-up status ----------------

    private static Matchmaker Tagged(TagInviteStore? store = null, List<string>? log = null) => new(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1)
    {
        StaleAfter = 1e6, NoCpuPartner = true, Invites = store, Log = log == null ? null : log.Add,
    };

    [Fact]
    public void TeamUpState_names_what_the_partner_is_doing()
    {
        var mm = Tagged();
        // nobody searches: no status for a card that is not in the queue
        Assert.Null(mm.TeamUpState(20, 0));
        var a = Tag(20, 10);
        mm.Entry(a, 0);
        Assert.Equal("partner_not_searching", mm.TeamUpState(20, 1));
        // the partner is queued, but for something else (Mix Match): it cannot pair
        var other = Solo(Mix, am: 10);
        mm.Entry(other, 2);
        Assert.Equal("partner_other_mode", mm.TeamUpState(20, 3));
        // the partner switches to Team Up: the pair forms
        mm.Cancel(N(other), 4);
        var b = Tag(10, 20);
        mm.Entry(b, 5);
        Assert.NotNull(mm.Check(N(a), 6).Room);
        Assert.Equal("paired", mm.TeamUpState(20, 6));
        Assert.Equal("paired", mm.TeamUpState(10, 6));
        // a card in an ordinary search with no tag codes has no team-up status
        Assert.Null(mm.TeamUpState(999, 6));
        mm.Entry(Solo(Mix, am: 999), 7);
        Assert.Null(mm.TeamUpState(999, 8));
    }

    [Fact]
    public void TeamUpState_says_partner_in_team_up_to_a_card_searching_another_mode_with_its_tag_code()
    {
        var store = new TagInviteStore();
        var code = store.Create(1_000_001, "A");
        store.Join(code, 2_000_001, "B");
        var mm = Tagged(store);
        mm.RegisterTagSearch(1_000_001, new[] { code });
        mm.RegisterTagSearch(2_000_001, new[] { code });
        // card A searches Mix with its tag code registered; its partner B searches Team Up
        mm.Entry(Solo(Mix, am: 1_000_001), 0);
        Assert.Equal("partner_not_searching", mm.TeamUpState(1_000_001, 1));
        mm.Entry(Solo(Matchmaker.OnlineTagWorld, am: 2_000_001, attr2: 1_000_001), 2);
        Assert.Equal("partner_in_team_up", mm.TeamUpState(1_000_001, 3));
        // B in Team Up, A still elsewhere: B is told A is in another mode
        Assert.Equal("partner_other_mode", mm.TeamUpState(2_000_001, 3));
    }

    [Fact]
    public void TeamUpState_gives_no_ids_codes_or_addresses_only_one_of_the_four_words()
    {
        var store = new TagInviteStore();
        var code = store.Create(1_000_001, "A");
        store.Join(code, 2_000_001, "B");
        var mm = Tagged(store);
        mm.RegisterTagSearch(1_000_001, new[] { code });
        mm.Entry(Solo(Mix, am: 1_000_001), 0);
        var s = mm.TeamUpState(1_000_001, 1);
        Assert.Contains(s, new[] { "partner_not_searching", "partner_in_team_up", "partner_other_mode", "paired" });
    }

    // ---------------- cross-server: the host tells the cab's home ----------------

    [Fact]
    public async Task CrossServerRoom_NoRelaySeat_TheHomeOfThatCabTellsItsClient()
    {
        var w = new FedWorld();
        void Tweak(Matchmaker mm) { mm.Relay = Hub(); mm.NoShowRelaySeconds = 20; mm.NoCpuPartner = true; mm.RelayUnsupportedRememberSeconds = 900; }
        var la = w.Add("la", 101, mmTweak: Tweak);
        var fr = w.Add("fr", 202, mmTweak: Tweak);
        w.Start();
        PlayerConn Wired() => new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 };
        var team = w.Enter(fr, Mix, Wired(), team: true, partnerConn: Wired());
        var s1 = w.Enter(la, Mix, Wired());
        var s2 = w.Enter(la, Mix, Wired());
        await w.Pump(4);
        var room = w.Room(fr, team.Node);
        Assert.NotNull(room);
        Assert.NotNull(w.Room(la, s1.Node)); Assert.NotNull(w.Room(la, s2.Node));
        var host = w.Servers.Single(x => x.Mm.FedCounters().Committed == 1);
        var hub = host.Mm.Relay!;
        int Slot(uint node) => room!.Clients.ToList().FindIndex(c => c.Client.NodeId == node);
        // the three other seats register; the team partner's hook (never used this relay) does not
        foreach (var n in new[] { team.Node, s1.Node, s2.Node }) Hello(hub, room!.RoomId, n, Slot(n), w.Now());
        w.Offset += 21;
        foreach (var sv in w.Servers) sv.Mm.Check(sv == fr ? team.Node : s1.Node, w.Now());
        await w.Pump(3);
        var partnerAm = (uint)team.E.Groups[0].Player.BanapassportAmId;
        // the partner's card is told on its home (fr), no other card is
        Assert.True(fr.Mm.UpdateNeeded(partnerAm, w.Now()));
        Assert.False(fr.Mm.UpdateNeeded(team.Am, w.Now()));
        Assert.False(la.Mm.UpdateNeeded(s1.Am, w.Now()));
        Assert.False(la.Mm.UpdateNeeded(s2.Am, w.Now()));
        // the host also keeps the other server's cab out of rooms that need the relay (cross-server rooms do): it is marked there too
        string All(FedServer sv) { lock (sv.Log) return string.Join("\n", sv.Log); }
        Assert.Contains("RELAY-SUPPORT", All(fr));
    }
}
