using System.Text.Json;
using System.Text.RegularExpressions;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

// Taipei, Dec 7: one cab that could not connect to its peers was in 20 rooms of 3+ humans and 16 of them ended 33-45 s after
// the match (175 of 187 rooms without it played on). The same other players kept being matched with it. The repeat-failure bench
// holds a cab out of matching when it is clearly the common factor of 3 failed rooms in a row, and only that cab.
public class RepeatFailureBenchTests
{
    private const uint Mix = 23, ClassTeam = 14;
    private const uint X = 1001, A = 1002, B = 1003, C = 1004, D = 1005, E = 1006, F = 1007;

    private static Client Cl(uint node, uint? globalPort = null)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"PCB{node}", LocId = "JPN0JPN1", PrefCode = 1, GlobalIpaddress = $"203.0.113.{node % 250}",
            LocalIpaddress = $"192.168.1.{node % 250}", LocalPort = 48000 + node % 16, GlobalPort = globalPort ?? 48000 + node % 16,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private static Request.EntryMatching Entry(uint node, uint apply, uint world, uint? member = null, uint? globalPort = null)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cl(node, globalPort), MatchingTimeout = 150, SeqNum = 1, CreateRoomFlag = 1,
            Myplayer = new Player { BanapassportAmId = node },
            World = new World { MuchaGameId = "GIB1", Version = 106547, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = world == Mix ? 0 : 1 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 3 });
        if (member != null)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(member.Value), Player = new Player { BanapassportAmId = member.Value } });
        return e;
    }

    /// <summary>The Taipei policy (4 humans only) plus the bench. <paramref name="bench"/> 0 = off.</summary>
    private static Matchmaker New(List<string> log, double bench = 600, bool noCpu = true) =>
        new(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3,
            NoCpuPartner = noCpu,
            ContinuePairMode = Matchmaker.ContinuePairPolicy.VsCpu, ContinuePairSeconds = 12,
            ContinuePairScope = Matchmaker.ContinuePairScopeKind.AnyDuo, ContinuePairAfterCpuSeconds = 2,
            CpuPartnerCancelSeconds = 5, PlaceCpuPartnerTeams = true,
            RoomEndLog = true,
            BenchSeconds = bench, BenchStrikes = 3, BenchWindowSeconds = 1800, RoomFailSeconds = 60, LogRoomFailNet = true,
            Log = log.Add,
        };

    private sealed class Sim
    {
        public readonly Matchmaker Mm;
        public readonly List<string> Log;
        public double T = 100;
        private readonly Dictionary<uint, uint> _apply = new();
        public Sim(Matchmaker mm, List<string> log) { Mm = mm; Log = log; }

        public uint Apply(uint n) => _apply[n] = _apply.GetValueOrDefault(n) + 1;

        /// <summary>Everyone leaves the queue (a quiet minute), then the four enter, get a room and fetch it (except <paramref name="noFetch"/>).</summary>
        public Matchmaker.Room Form(uint[] nodes, uint world = Mix, uint[]? noFetch = null)
        {
            T += 100;
            foreach (var n in new[] { X, A, B, C, D, E, F }) Mm.Cancel(n, T);
            foreach (var n in nodes) Assert.Equal(ErrorCode.Success, Mm.Entry(Entry(n, Apply(n), world), T));
            var r = Mm.Check(nodes[0], T + 0.5).Room;
            Assert.True(r != null, "no room for " + string.Join(",", nodes) + " at t=" + T + "\n" + string.Join("\n", Log.TakeLast(25)));
            Assert.Equal(4, r!.Humans);
            foreach (var n in nodes.Except(noFetch ?? Array.Empty<uint>())) Mm.Check(n, T + 1);
            return r;
        }

        /// <summary>The load never finishes: two cabs re-enter ~35 s after the match (the game sends them back to waiting practice).</summary>
        public void Fail(uint[] nodes, uint world = Mix, uint[]? noFetch = null)
        {
            Form(nodes, world, noFetch);
            T += 35;
            Mm.Entry(Entry(nodes[0], Apply(nodes[0]), world), T);
            Mm.Entry(Entry(nodes[1], Apply(nodes[1]), world), T + 1);
        }

        /// <summary>A room that plays on: the cabs re-enter 200 s after the match.</summary>
        public void Play(uint[] nodes)
        {
            Form(nodes);
            T += 200;
            foreach (var n in nodes) Mm.Entry(Entry(n, Apply(n), Mix), T);
        }
    }

    private static (Sim S, List<string> Log) Start(double bench = 600, bool noCpu = true)
    {
        var log = new List<string>();
        return (new Sim(New(log, bench, noCpu), log), log);
    }

    private static List<string> Adds(List<string> log) => log.Where(l => l.StartsWith("BENCH add ")).ToList();

    private static string CabOfNode(uint node) => ServerInfinite.Lobbies.EventIds.Cab($"PCB{node}")!;

    [Fact]
    public void Defaults_matchmaker_off_config_on_with_sane_numbers()
    {
        var mm = new Matchmaker(3, true, 15, 1);
        Assert.Equal(0, mm.BenchSeconds);
        Assert.False(mm.LogRoomFailNet);
        var cfg = new OnlineMatchingConfigurations();
        Assert.Equal(15, cfg.BenchSeconds);
        Assert.Equal(3, cfg.BenchStrikes);
        Assert.Equal(60, cfg.RoomFailSeconds);
        Assert.Equal(1800, cfg.BenchWindowSeconds);
        Assert.True(cfg.LogRoomFailNet);
    }

    [Fact]
    public void The_common_factor_is_benched_after_three_failed_rooms_and_nobody_else()
    {
        var (s, log) = Start();
        s.Fail(new[] { X, A, B, C });
        s.Fail(new[] { X, A, D, E });   // X and A are tied at 2
        Assert.Empty(Adds(log));
        s.Fail(new[] { X, B, D, F });   // X is at 3, B and D at 2
        var add = Assert.Single(Adds(log));
        Assert.Contains($"cab={CabOfNode(X)} node={X} ", add);
        Assert.Contains("3 failed rooms in a row", add);
        Assert.Contains("held out of matching for 600s", add);
        Assert.Equal(1, s.Mm.BenchCount);
        Assert.DoesNotContain(log, l => l.StartsWith("BENCH add ") && l.Contains($"node={A} "));
    }

    [Fact]
    public void The_same_four_failing_again_and_again_benches_nobody()
    {
        var (s, log) = Start();
        for (var i = 0; i < 5; i++) s.Fail(new[] { X, A, B, C });
        Assert.Empty(Adds(log));
        Assert.Equal(0, s.Mm.BenchCount);
    }

    [Fact]
    public void The_only_cab_that_never_fetched_the_room_is_the_culprit_even_when_the_group_repeats()
    {
        var (s, log) = Start();
        for (var i = 0; i < 3; i++) s.Fail(new[] { A, B, C, X }, noFetch: new[] { X });
        var add = Assert.Single(Adds(log));
        Assert.Contains($"node={X} ", add);
        Assert.Contains("never fetched", add);
    }

    [Fact]
    public void A_room_played_through_ends_the_run()
    {
        var (s, log) = Start();
        s.Fail(new[] { X, A, B, C });
        s.Fail(new[] { X, A, D, E });   // X is at 2
        s.Play(new[] { X, A, D, E });   // X plays a whole room: its run is over
        s.Fail(new[] { X, B, C, F });   // without the reset X would be at 3 and the clear leader here
        Assert.Empty(Adds(log));
    }

    [Fact]
    public void Old_failures_are_forgotten_after_the_window()
    {
        var (s, log) = Start();
        s.Fail(new[] { X, A, B, C });
        s.Fail(new[] { X, A, D, E });
        s.T += 2000;   // longer than BenchWindowSeconds (1800)
        s.Fail(new[] { X, B, D, F });
        Assert.Empty(Adds(log));
    }

    [Fact]
    public void A_failure_that_is_not_a_reentry_does_not_count_and_off_means_off()
    {
        var (s0, log0) = Start(bench: 0);
        s0.Fail(new[] { X, A, B, C });
        s0.Fail(new[] { X, A, D, E });
        s0.Fail(new[] { X, B, D, F });
        Assert.Empty(Adds(log0));
        Assert.DoesNotContain(log0, l => l.StartsWith("BENCH"));
    }

    private static Sim Benched(bool noCpu = true)
    {
        var (s, log) = Start(noCpu: noCpu);
        s.Fail(new[] { X, A, B, C });
        s.Fail(new[] { X, A, D, E });
        s.Fail(new[] { X, B, D, F });
        Assert.Single(Adds(log));
        return s;
    }

    [Fact]
    public void A_benched_cab_waits_without_an_error_and_is_never_matched_or_given_cpu_fill()
    {
        var s = Benched(noCpu: false);   // short-handed rooms would normally be allowed here
        s.T += 100;
        foreach (var n in new[] { A, B, C, D, E, F }) s.Mm.Cancel(n, s.T);
        var t0 = s.T;
        Assert.Equal(ErrorCode.Success, s.Mm.Entry(Entry(X, s.Apply(X), Mix), t0));
        Assert.Contains(s.Log, l => l.StartsWith($"BENCH hold cab={CabOfNode(X)} node={X} ") && l.Contains("answer=WAIT"));
        Assert.Equal(ErrorCode.Success, s.Mm.Entry(Entry(A, s.Apply(A), Mix), t0 + 1));
        // a long wait (inside the cabinet's own 150 s timeout): still no room, though a short-handed CPU room would have formed
        // after the 3 s fill time, and no error answer
        for (var dt = 5.0; dt < 140; dt += 5)
        {
            var other = s.Mm.Check(A, t0 + dt);
            Assert.Null(other.Room);
            var mine = s.Mm.Check(X, t0 + dt);
            Assert.Null(mine.Room);
            Assert.Equal(ErrorCode.Success, mine.Code);
        }
        Assert.DoesNotContain(s.Log, l => l.StartsWith("BENCH release"));
        // control: the partner with a different cab gets the room the policy allows (so the wait above was the bench)
        s.Mm.Cancel(X, t0 + 141);
        Assert.Equal(ErrorCode.Success, s.Mm.Entry(Entry(B, s.Apply(B), Mix), t0 + 142));
        Assert.NotNull(s.Mm.Check(B, t0 + 147).Room ?? s.Mm.Check(A, t0 + 147).Room);
    }

    [Fact]
    public void A_benched_cab_is_released_after_the_bench_time_and_matches_again()
    {
        var s = Benched();
        s.T += 100;
        foreach (var n in new[] { A, B, C, D, E, F }) s.Mm.Cancel(n, s.T);
        var t0 = s.T;
        s.Mm.Entry(Entry(X, s.Apply(X), Mix), t0);
        foreach (var n in new[] { A, B, C })
            s.Mm.Entry(Entry(n, s.Apply(n), Mix), t0 + 1);
        Assert.Null(s.Mm.Check(X, t0 + 30).Room);
        Assert.Null(s.Mm.Check(A, t0 + 30).Room);
        // the bench began ~35 s into the third room; it ends 600 s after that
        var tEnd = t0 + 700;
        foreach (var n in new[] { A, B, C }) s.Mm.Check(n, tEnd - 1);
        s.Mm.Check(X, tEnd - 1);
        var room = s.Mm.Check(X, tEnd).Room ?? s.Mm.Check(A, tEnd + 1).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        var rel = Assert.Single(s.Log, l => l.StartsWith("BENCH release "));
        Assert.Contains($"cab={CabOfNode(X)} node={X} ", rel);
        Assert.Contains("reason=expired", rel);
    }

    [Fact]
    public void A_15_second_hold_keeps_the_benched_cab_out_for_15s_and_releases_it_after()
    {
        var (s, log) = Start(bench: 15);
        s.Fail(new[] { X, A, B, C });
        s.Fail(new[] { X, A, D, E });   // X and A are tied at 2
        s.Fail(new[] { X, B, D, F });   // X is at 3: benched (the third failed room is judged at s.T, when the cabs re-enter)
        Assert.Contains("held out of matching for 15s", Assert.Single(Adds(log)));
        var benchedAt = s.T;
        foreach (var n in new[] { A, B, C, D, E, F }) s.Mm.Cancel(n, benchedAt + 1);

        // still held 14 s later: X waits, the other three do not get it
        s.Mm.Entry(Entry(X, s.Apply(X), Mix), benchedAt + 2);
        foreach (var n in new[] { A, B, C }) s.Mm.Entry(Entry(n, s.Apply(n), Mix), benchedAt + 2);
        Assert.Null(s.Mm.Check(X, benchedAt + 14).Room);
        Assert.Contains(log, l => l.StartsWith("BENCH hold ") && l.Contains($"node={X} "));
        Assert.DoesNotContain(log, l => l.StartsWith("BENCH release "));

        // released 15 s after the bench began, and matched like everyone else
        var room = s.Mm.Check(X, benchedAt + 15.5).Room ?? s.Mm.Check(A, benchedAt + 16).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        var rel = Assert.Single(log, l => l.StartsWith("BENCH release "));
        Assert.Contains($"node={X} ", rel);
        Assert.Contains("reason=expired after 15s", rel);
    }

    [Fact]
    public void A_pair_waits_when_one_member_is_benched()
    {
        var s = Benched();
        s.T += 100;
        foreach (var n in new[] { A, B, C, D, E, F }) s.Mm.Cancel(n, s.T);
        var t0 = s.T;
        // control first: two other duos form a class team room at once
        const uint P = 2001, Q = 2002, R = 2003, S2 = 2004, Y = 2005;
        s.Mm.Entry(Entry(P, 1, ClassTeam, Q), t0);
        s.Mm.Entry(Entry(R, 1, ClassTeam, S2), t0);
        Assert.NotNull(s.Mm.Check(P, t0 + 1).Room);
        // X and its teammate Y against the duo P+Q: never while X is benched
        s.Mm.Cancel(P, t0 + 2); s.Mm.Cancel(R, t0 + 2);
        s.Mm.Entry(Entry(X, 5, ClassTeam, Y), t0 + 100);
        s.Mm.Entry(Entry(P, 9, ClassTeam, Q), t0 + 100);
        for (var dt = 101.0; dt < 400; dt += 5)
        {
            s.Mm.Check(P, t0 + dt);
            Assert.Null(s.Mm.Check(X, t0 + dt).Room);
        }
        Assert.Contains(s.Log, l => l.StartsWith("BENCH hold ") && l.Contains($"node={X} "));
    }

    [Fact]
    public void A_benched_cab_is_not_exported_to_peers()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101, crossAfter: 15, mmTweak: m =>
        {
            m.BenchSeconds = 600; m.BenchStrikes = 3; m.BenchWindowSeconds = 1800; m.RoomFailSeconds = 60; m.RoomEndLog = true;
        });
        var fr = w.Add("fr", 202, crossAfter: 15);
        w.Start();
        var t = w.Now();
        void Round(uint[] nodes)
        {
            t += 100;
            foreach (var n in new[] { X, A, B, C, D, E, F }) la.Mm.Cancel(n, t);
            foreach (var n in nodes) la.Mm.Entry(Entry(n, (uint)(t * 10) % 100000 + 1, Mix), t);
            Assert.NotNull(la.Mm.Check(nodes[0], t + 0.5).Room);
            foreach (var n in nodes) la.Mm.Check(n, t + 1);
            t += 35;
            la.Mm.Entry(Entry(nodes[0], (uint)(t * 10) % 100000 + 2, Mix), t);
            la.Mm.Entry(Entry(nodes[1], (uint)(t * 10) % 100000 + 3, Mix), t + 1);
        }
        Round(new[] { X, A, B, C });
        Round(new[] { X, A, D, E });
        Round(new[] { X, B, D, F });
        lock (la.Log) Assert.Single(la.Log, l => l.StartsWith("BENCH add "));
        // X is waiting and old enough to be sent out, as A is: only A is exported
        t += 100;
        foreach (var n in new[] { A, B, C, D, E, F }) la.Mm.Cancel(n, t);
        la.Mm.Entry(Entry(X, 777, Mix), t - 60);
        la.Mm.Entry(Entry(A, 778, Mix), t - 60);
        var exported = la.Mm.ExportTickets(t);
        var nodes2 = exported.Select(o => ProtoBuf.Serializer.Deserialize<Request.EntryMatching>((ReadOnlySpan<byte>)o.Entry).Myclient.NodeId).ToList();
        Assert.Contains(A, nodes2);
        Assert.DoesNotContain(X, nodes2);
    }

    // ------------------------------------------------------------------ portMap on room failure

    [Fact]
    public void A_failed_room_logs_each_cabs_game_port_stun_port_and_router_mapping_without_any_address()
    {
        var log = new List<string>();
        var mm = New(log);
        mm.PortMapOf = am => am switch
        {
            A => new PortMapInfo("mapped", "UPnP", new[] { new PortMapPort(48000 + (int)(A % 16), 48000 + (int)(A % 16), true) }),
            B => new PortMapInfo("failed", null, new[] { new PortMapPort(48000 + (int)(B % 16), 0, false) }),
            C => new PortMapInfo("shared", "UPnP", new[] { new PortMapPort(48000 + (int)(C % 16), 60001, true) }),
            _ => null,
        };
        var s = new Sim(mm, log);
        s.T += 100;
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(A, 1, Mix), s.T));
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(B, 1, Mix), s.T));
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(C, 1, Mix, globalPort: 51234), s.T));
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(D, 1, Mix), s.T));
        Assert.NotNull(mm.Check(A, s.T + 1).Room);
        foreach (var n in new[] { A, B, C, D }) mm.Check(n, s.T + 2);
        mm.Entry(Entry(A, 2, Mix), s.T + 34);
        var line = Assert.Single(log, l => l.StartsWith("ROOM-FAIL "));
        Assert.Contains($"cab={CabOfNode(A)} game-port={48000 + A % 16} stun-port={48000 + A % 16} kept", line);
        Assert.Contains("portmap=mapped/UPnP router-port=48010 same-as-stun".Replace("48010", (48000 + A % 16).ToString()), line);
        Assert.Contains("portmap=failed router-port=closed", line);
        Assert.Contains("stun-port=51234 remapped", line);
        Assert.Contains("portmap=shared/UPnP router-port=60001 differs-from-stun", line);
        Assert.Contains("portmap=none", line);   // D reported nothing
        Assert.DoesNotMatch(new Regex(@"\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}"), line);
        // once per room: the second cab's re-entry adds no second line
        mm.Entry(Entry(B, 2, Mix), s.T + 35);
        Assert.Single(log, l => l.StartsWith("ROOM-FAIL "));
    }

    [Fact]
    public void A_room_that_plays_on_logs_no_failure_line()
    {
        var (s, log) = Start();
        s.Play(new[] { A, B, C, D });
        Assert.DoesNotContain(log, l => l.StartsWith("ROOM-FAIL"));
    }

    // ------------------------------------------------------------------ presence: the Client's portMap

    [Fact]
    public void Presence_keeps_a_cleaned_port_map_for_the_log_and_never_serves_it()
    {
        var json = """
            {"pilotId":4242,"name":"N","connection":"wired","quality":"stable","portMap":
             {"state":"mapped","via":"UPnP","ports":[{"port":48010,"externalPort":48010,"mapped":true},{"port":80,"externalPort":80,"mapped":true},
             {"port":48001,"externalPort":70000,"mapped":true},{"port":48002,"externalPort":0,"mapped":false}]}}
            """;
        var report = JsonSerializer.Deserialize<PresenceReport>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var store = new PlayerPresenceStore();
        store.Upsert(report, now: 10);
        var pm = store.PortMapOf(4242, 11)!;
        Assert.Equal("mapped", pm.State);
        Assert.Equal("UPnP", pm.Via);
        Assert.Equal(new[] { new PortMapPort(48010, 48010, true), new PortMapPort(48002, 0, false) }, pm.Ports);   // 80 and 70000 dropped
        Assert.Null(store.PortMapOf(4242, 10 + PlayerPresenceStore.DefaultTtl + 1));   // stale presence: nothing
        // an omitted value clears it; an unknown state word is ignored
        store.Upsert(new PresenceReport { PilotId = 4242, PortMap = new PortMapIn { State = "192.168.1.1", Ports = new() } }, now: 12);
        Assert.Null(store.PortMapOf(4242, 13));
        store.Upsert(new PresenceReport { PilotId = 4242, PortMap = new PortMapIn { State = "failed", Via = "evil", Ports = new() } }, now: 14);
        Assert.Equal(("failed", null), (store.PortMapOf(4242, 15)!.State, store.PortMapOf(4242, 15)!.Via));
        store.Upsert(new PresenceReport { PilotId = 4242 }, now: 16);
        Assert.Null(store.PortMapOf(4242, 17));
    }
}
