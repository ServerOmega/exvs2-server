using nue.protocol.mms;
using Exvs2.Master.Protocol;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-05 hook lock] Cabs running different hook DLL builds never share a room; players with no key meet each other only.
public class HookLockTests
{
    private uint _node = 700;

    private static readonly string A = new('a', 64), B = new('b', 64), C = new('C', 64);

    private static Client Cl(uint node)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"P{node}", LocId = $"L{node}", PrefCode = 13,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private Request.EntryMatching Entry(uint world, uint am, uint? partnerAm = null)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(++_node), MatchingTimeout = 600,
            Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        if (partnerAm is uint p)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(++_node), Player = new Player { BanapassportAmId = p } });
        return e;
    }

    private const uint OneOnOne = 20, Mix = 23;

    private static Matchmaker New(Dictionary<uint, string> keys, bool enabled = true) =>
        new(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, HookLockEnabled = enabled,
            HookKeyOf = am => keys.TryGetValue(am, out var k) ? k : HookLock.Unknown,
        };

    // ---------------- the key ----------------

    [Fact]
    public void Keys_are_sorted_lowercase_hash_sets_and_anything_malformed_is_unknown()
    {
        Assert.Equal(A, HookLock.Normalize(A.ToUpperInvariant()));
        Assert.Equal($"{A}+{B}", HookLock.Normalize($"{B}, {A}"));
        Assert.Equal($"{A}+{B}", HookLock.Normalize($"{A},{B},{A}"));
        Assert.Equal(HookLock.Unknown, HookLock.Normalize(null));
        Assert.Equal(HookLock.Unknown, HookLock.Normalize(""));
        Assert.Equal(HookLock.Unknown, HookLock.Normalize("1.3.2"));
        Assert.Equal(HookLock.Unknown, HookLock.Normalize($"{A},nothex"));          // never a partial key
        Assert.Equal(HookLock.Unknown, HookLock.Normalize(string.Join(",", Enumerable.Range(0, 9).Select(i => new string((char)('0' + i), 64)))));
        // a newer Client's per-cab key wins over the older all-folders list
        Assert.Equal(B, HookLock.KeyOf(B, $"{A},{B}"));
        Assert.Equal($"{A}+{B}", HookLock.KeyOf(null, $"{A},{B}"));
        Assert.Equal($"{A}+{B}", HookLock.KeyOf("garbage", $"{A},{B}"));
        Assert.Equal("aaaaaaaa+bbbbbbbb", HookLock.Short($"{A}+{B}"));
        Assert.Equal("unknown", HookLock.Short(""));
    }

    [Fact]
    public void Presence_keeps_the_latest_key_and_goes_unknown_when_stale_left_or_no_longer_reported()
    {
        var p = new PlayerPresenceStore();
        Assert.Equal(HookLock.Unknown, p.HookKeyOf(7, 0));
        p.Upsert(new PresenceReport { PilotId = 7, HookSha256 = A }, 0);                // a 2026-12-02+ Client
        Assert.Equal(A, p.HookKeyOf(7, 1));
        p.Upsert(new PresenceReport { PilotId = 7, HookSha256 = $"{A},{B}", HookKey = B }, 2);
        Assert.Equal(B, p.HookKeyOf(7, 3));
        Assert.Equal(HookLock.Unknown, p.HookKeyOf(7, 1000));                            // stale (TTL 90 s)
        p.Upsert(new PresenceReport { PilotId = 7 }, 4);                                 // stopped saying it
        Assert.Equal(HookLock.Unknown, p.HookKeyOf(7, 5));
        p.Upsert(new PresenceReport { PilotId = 7, HookKey = A, CardDllKey = B, LmDllKey = C }, 6);
        Assert.Equal(new DllSet(A, B, C.ToLowerInvariant()), p.DllsOf(7, 6.5));
        p.Leave(7, 7);
        Assert.Equal(HookLock.Unknown, p.HookKeyOf(7, 8));
        Assert.Equal(DllSet.Empty, p.DllsOf(7, 8));
        p.Upsert(new PresenceReport { PilotId = 8, HookKey = A, CardDllKey = "not-a-hash", LmDllKey = B }, 0);
        Assert.Equal(new DllSet(A, "", B), p.DllsOf(8, 1));          // a bad card hash is unknown, the others stay
    }

    // ---------------- pairing ----------------

    [Fact]
    public void Different_builds_never_pair_even_after_a_long_wait()
    {
        var mm = New(new() { [1] = A, [2] = B });
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 2);
        mm.Entry(a, 0); mm.Entry(b, 1);
        Assert.Null(mm.Check(a.Myclient.NodeId, 2).Room);
        Assert.Null(mm.Check(b.Myclient.NodeId, 2).Room);
        Assert.Null(mm.Check(a.Myclient.NodeId, 5000).Room);
        Assert.True(mm.HookLockBlocks > 0);
    }

    [Fact]
    public void Same_build_pairs_and_case_does_not_matter()
    {
        var mm = New(new() { [1] = A, [2] = A.ToUpperInvariant() });
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 2);
        mm.Entry(a, 0); mm.Entry(b, 1);
        Assert.NotNull(mm.Check(a.Myclient.NodeId, 2).Room);
        Assert.Equal(0, mm.HookLockBlocks);
    }

    [Fact]
    public void Unknown_players_meet_each_other_but_never_a_player_with_a_key()
    {
        var mixed = New(new() { [1] = A });                                              // pilot 2 reported no key
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 2);
        mixed.Entry(a, 0); mixed.Entry(b, 1);
        Assert.Null(mixed.Check(a.Myclient.NodeId, 2).Room);
        Assert.Null(mixed.Check(b.Myclient.NodeId, 5000).Room);

        var old = New(new());                                                            // both on old Clients
        var c = Entry(OneOnOne, 1); var d = Entry(OneOnOne, 2);
        old.Entry(c, 0); old.Entry(d, 1);
        Assert.NotNull(old.Check(c.Myclient.NodeId, 2).Room);
    }

    [Fact]
    public void Off_means_pairing_is_exactly_as_before()
    {
        var mm = New(new() { [1] = A, [2] = B }, enabled: false);
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 2);
        mm.Entry(a, 0); mm.Entry(b, 1);
        Assert.NotNull(mm.Check(a.Myclient.NodeId, 2).Room);
        Assert.Equal(0, mm.HookLockBlocks);
        var bare = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1) { StaleAfter = 1e6, HookLockEnabled = true };
        var c = Entry(OneOnOne, 1); var d = Entry(OneOnOne, 2);
        bare.Entry(c, 0); bare.Entry(d, 1);
        Assert.NotNull(bare.Check(c.Myclient.NodeId, 2).Room);                           // no lookup = everyone unknown
    }

    [Fact]
    public void Four_players_split_by_build()
    {
        var mm = New(new() { [1] = A, [2] = B, [3] = A, [4] = B });
        var e = new[] { Entry(OneOnOne, 1), Entry(OneOnOne, 2), Entry(OneOnOne, 3), Entry(OneOnOne, 4) };
        for (var i = 0; i < e.Length; i++) mm.Entry(e[i], i * 0.1);
        var r1 = mm.Check(e[0].Myclient.NodeId, 2).Room; var r3 = mm.Check(e[2].Myclient.NodeId, 2).Room;
        var r2 = mm.Check(e[1].Myclient.NodeId, 2).Room; var r4 = mm.Check(e[3].Myclient.NodeId, 2).Room;
        Assert.NotNull(r1); Assert.Equal(r1, r3);
        Assert.NotNull(r2); Assert.Equal(r2, r4);
        Assert.NotEqual(r1, r2);
    }

    [Fact]
    public void Mix_match_needs_four_humans_on_one_build_and_a_mixed_duo_finds_nobody()
    {
        var bad = New(new() { [1] = A, [2] = B, [3] = A, [4] = A });
        var duo = Entry(Mix, 1, 2); var s3 = Entry(Mix, 3); var s4 = Entry(Mix, 4);
        bad.Entry(duo, 0); bad.Entry(s3, 0); bad.Entry(s4, 0);
        Assert.Null(bad.Check(duo.Myclient.NodeId, 1).Room);
        Assert.Null(bad.Check(s3.Myclient.NodeId, 1).Room);                              // and the two solos alone make no 1v1

        var oneOff = New(new() { [1] = A, [2] = A, [3] = A, [4] = C });
        var d2 = Entry(Mix, 1, 2); var t3 = Entry(Mix, 3); var t4 = Entry(Mix, 4);
        oneOff.Entry(d2, 0); oneOff.Entry(t3, 0); oneOff.Entry(t4, 0);
        Assert.Null(oneOff.Check(d2.Myclient.NodeId, 1).Room);

        var fine = New(new() { [1] = A, [2] = A, [3] = A, [4] = A });
        var d3 = Entry(Mix, 1, 2); var u3 = Entry(Mix, 3); var u4 = Entry(Mix, 4);
        fine.Entry(d3, 0); fine.Entry(u3, 0); fine.Entry(u4, 0);
        var room = fine.Check(d3.Myclient.NodeId, 1).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Clients.Count);
    }

    [Fact]
    public void Game_dlls_are_ignored_until_IncludeGameDlls_is_on_and_a_missing_slot_is_unknown()
    {
        var sets = new Dictionary<uint, DllSet>
        {
            [1] = new(A, B, C.ToLowerInvariant()),
            [2] = new(A, B, C.ToLowerInvariant()),
            [3] = new(A, A, C.ToLowerInvariant()),     // same hook, different bngrw
            [4] = new(A, B, C.ToLowerInvariant()),
        };
        Matchmaker Mm(bool include) => new(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, HookLockEnabled = true, HookLockIncludeGameDlls = include,
            HookDllsOf = am => sets.TryGetValue(am, out var d) ? d : DllSet.Empty,
        };

        // off: same hook is enough (today's default, so we can compare hashes first)
        var off = Mm(false);
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 3);
        off.Entry(a, 0); off.Entry(b, 1);
        Assert.NotNull(off.Check(a.Myclient.NodeId, 2).Room);

        // on: different bngrw never pair, even after a long wait
        var on = Mm(true);
        var c = Entry(OneOnOne, 1); var d = Entry(OneOnOne, 3);
        on.Entry(c, 0); on.Entry(d, 1);
        Assert.Null(on.Check(c.Myclient.NodeId, 2).Room);
        Assert.Null(on.Check(c.Myclient.NodeId, 5000).Room);
        Assert.True(on.HookLockBlocks > 0);

        var same = Mm(true);
        var e = Entry(OneOnOne, 1); var f = Entry(OneOnOne, 2);
        same.Entry(e, 0); same.Entry(f, 1);
        Assert.NotNull(same.Check(e.Myclient.NodeId, 2).Room);

        // both missing bngrw (and lmgrw) still meet; a known bngrw does not meet a missing one
        sets[5] = new(A, "", "");
        sets[6] = new(A, "", "");
        sets[7] = new(A, B, "");
        var miss = Mm(true);
        var g = Entry(OneOnOne, 5); var h = Entry(OneOnOne, 6);
        miss.Entry(g, 0); miss.Entry(h, 1);
        Assert.NotNull(miss.Check(g.Myclient.NodeId, 2).Room);
        var mixed = Mm(true);
        var i = Entry(OneOnOne, 5); var j = Entry(OneOnOne, 7);
        mixed.Entry(i, 0); mixed.Entry(j, 1);
        Assert.Null(mixed.Check(i.Myclient.NodeId, 2).Room);
    }

    [Fact]
    public void The_kept_apart_log_line_says_hook_only_or_hook_and_game_files_and_never_a_full_hash()
    {
        var sets = new Dictionary<uint, DllSet> { [1] = new(A, B, ""), [2] = new(A, A, "") };
        Matchmaker Mm(bool include, List<string> log) => new(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, HookLockEnabled = true, HookLockIncludeGameDlls = include,
            HookDllsOf = am => sets.TryGetValue(am, out var d) ? d : DllSet.Empty, Log = log.Add,
        };
        var withDlls = new List<string>();
        var m = Mm(true, withDlls);
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 2);
        m.Entry(a, 0); m.Entry(b, 1);
        Assert.Null(m.Check(a.Myclient.NodeId, 2).Room);
        var line = Assert.Single(withDlls, l => l.StartsWith("hook-lock:"));
        Assert.Contains("hook or game file builds", line);
        Assert.DoesNotContain(A, line);
        Assert.DoesNotContain(B, line);
    }

    [Fact]
    public void Dispute_line_uses_eight_character_prefixes_and_no_player_ids()
    {
        var a = new DllSet(A, B, new string('c', 64));
        var b = DllSet.Empty;
        var line = HookLock.DisputeLine(42, "disputed", new[] { "team-disagrees" }, new[] { a, b });
        Assert.Equal("hook-dlls: room=42 disputed (team-disagrees) seats: hook=aaaaaaaa bngrw=bbbbbbbb lmgrw=cccccccc; hook=unknown bngrw=unknown lmgrw=unknown", line);
        Assert.DoesNotContain(A, line);            // never the full hash
        Assert.DoesNotContain("pilot", line, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(7u, HookLock.PilotOfGid("srv1-abc/7"));
        Assert.Null(HookLock.PilotOfGid("nope"));
        var set = HookLock.SetOf(A, null, B, null);
        Assert.Equal($"{A}/{B}/-", set.ForLock(true));
        Assert.Equal(A, set.ForLock(false));
        Assert.Equal(HookLock.Unknown, DllSet.Empty.ForLock(true));
        Assert.Equal("aaaaaaaa/bbbbbbbb/unknown", HookLock.Short(set.ForLock(true)));
    }
}

// [2026-12-05 hook lock] Federated tickets carry their home's keys; the lock applies across servers too.
public class HookLockFederationTests
{
    private const uint OneOnOne = 20;
    private static readonly string A = new('a', 64), B = new('b', 64);

    private static PlayerConn Wired() => new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 };

    private static (FedWorld W, FedServer La, FedServer Fr, Dictionary<uint, string> Keys) Two(bool lockOn = true)
    {
        var keys = new Dictionary<uint, string>();
        var w = new FedWorld();
        void Tweak(Matchmaker m) { m.HookLockEnabled = lockOn; m.HookKeyOf = am => keys.TryGetValue(am, out var k) ? k : HookLock.Unknown; }
        var la = w.Add("la", 101, mmTweak: Tweak);
        var fr = w.Add("fr", 202, mmTweak: Tweak);
        w.Start();
        return (w, la, fr, keys);
    }

    [Fact]
    public async Task Same_build_on_two_servers_still_pairs()
    {
        var (w, la, fr, keys) = Two();
        keys[(uint)(101 * 1_000_000 + 1)] = A; keys[(uint)(202 * 1_000_000 + 1)] = A;
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        Assert.Equal(A, keys[a.Am]); Assert.Equal(A, keys[b.Am]);
        await w.Pump(4);
        Assert.NotNull(w.Room(la, a.Node));
        Assert.NotNull(w.Room(fr, b.Node));
    }

    [Fact]
    public async Task Different_builds_on_two_servers_never_pair()
    {
        var (w, la, fr, keys) = Two();
        keys[(uint)(101 * 1_000_000 + 1)] = A; keys[(uint)(202 * 1_000_000 + 1)] = B;
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(4);
        Assert.Null(w.Room(la, a.Node));
        Assert.Null(w.Room(fr, b.Node));
        Assert.True(la.Mm.HookLockBlocks + fr.Mm.HookLockBlocks > 0);
    }

    [Fact]
    public void Export_sends_keys_only_while_the_lock_is_on()
    {
        var (w, la, _, keys) = Two(lockOn: false);
        keys[(uint)(101 * 1_000_000 + 1)] = A;
        w.Enter(la, OneOnOne, Wired());
        Assert.All(la.Mm.ExportTickets(w.Now()), t => Assert.Null(t.HookKeys));
        la.Mm.HookLockEnabled = true;
        var t = Assert.Single(la.Mm.ExportTickets(w.Now()));
        Assert.Equal(new[] { A }, t.HookKeys);
        Assert.Equal(new[] { "" }, t.CardDllKeys);          // hook-only lookup: game DLLs are unknown
        Assert.Equal(new[] { "" }, t.LmDllKeys);
    }

    [Fact]
    public async Task IncludeGameDlls_keeps_different_bngrw_apart_across_servers()
    {
        var sets = new Dictionary<uint, DllSet>();
        var w = new FedWorld();
        void Tweak(Matchmaker m)
        {
            m.HookLockEnabled = true; m.HookLockIncludeGameDlls = true;
            m.HookDllsOf = am => sets.TryGetValue(am, out var d) ? d : DllSet.Empty;
        }
        var la = w.Add("la", 101, mmTweak: Tweak);
        var fr = w.Add("fr", 202, mmTweak: Tweak);
        w.Start();
        sets[(uint)(101 * 1_000_000 + 1)] = new(A, B, "");
        sets[(uint)(202 * 1_000_000 + 1)] = new(A, new string('d', 64), "");
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(4);
        Assert.Null(w.Room(la, a.Node));
        Assert.Null(w.Room(fr, b.Node));
        var t = Assert.Single(la.Mm.ExportTickets(w.Now()));
        Assert.Equal(new[] { A }, t.HookKeys);
        Assert.Equal(new[] { B }, t.CardDllKeys);
    }
}

// [2026-12-05 hook lock] A disputed verdict logs 8-character hook / bngrw / lmgrw prefixes, never player ids.
public class HookLockDisputeLogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hook-dlls-log-" + Guid.NewGuid().ToString("n")[..10]);
    private readonly FedKey _key = FedKey.Create();
    private readonly DateTimeOffset _t0 = DateTimeOffset.UtcNow;
    private static readonly string A = new string('a', 64), B = new string('b', 64);

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    [Fact]
    public void A_team_disagrees_verdict_logs_each_seats_dll_prefixes()
    {
        var say = new List<string>();
        var cfg = new FedMatchLogConfigurations { Enabled = true, ClaimWindowHours = 1 };
        var w = new FedResultWatch(new FedMatchLog(Path.Combine(_root, "log"), _key, cfg, () => _t0), _key, cfg, () => _t0, say.Add)
        {
            HostOfRoom = r => Matchmaker.IsFedRoomId(r) ? _key.ServerId : null,
            WatchLocalRooms = true,
            DllsOf = am => am == 1 ? new DllSet(A, B, "") : am == 2 ? new DllSet(A, A, "") : DllSet.Empty,
        };
        const uint Room = 11;
        static System.Text.Json.Nodes.JsonNode Gid(FedKey key, uint am) =>
            System.Text.Json.Nodes.JsonValue.Create($"{key.ServerId}/{am}")!;
        w.OnRecord(new System.Text.Json.Nodes.JsonObject
        {
            ["type"] = "exvs2.match-record", ["v"] = 1, ["matchId"] = $"{_key.ServerId}/Lboot/{Room}", ["host"] = _key.ServerId,
            ["scope"] = "local", ["roomId"] = Room, ["world"] = 13, ["mode"] = "class-solo", ["committedAt"] = _t0.ToUnixTimeSeconds(),
            ["sides"] = new System.Text.Json.Nodes.JsonArray(
                new System.Text.Json.Nodes.JsonObject { ["team"] = 0, ["gids"] = new System.Text.Json.Nodes.JsonArray(Gid(_key, 1)) },
                new System.Text.Json.Nodes.JsonObject { ["team"] = 1, ["gids"] = new System.Text.Json.Nodes.JsonArray(Gid(_key, 2)) }),
        });
        w.OnLocalResult(1, Room, FedOutcome.Win, "", "card-server");
        w.OnLocalResult(2, Room, FedOutcome.Win, "", "card-server");   // both-win / disputed
        w.Pump();
        Assert.True(w.DisputedCount >= 1);
        var line = Assert.Single(say, x => x.StartsWith("hook-dlls:", StringComparison.Ordinal));
        Assert.Contains("room=11", line);
        Assert.Contains("hook=aaaaaaaa bngrw=bbbbbbbb lmgrw=unknown", line);
        Assert.Contains("hook=aaaaaaaa bngrw=aaaaaaaa lmgrw=unknown", line);
        Assert.DoesNotContain(A, line);
        Assert.DoesNotContain(_key.ServerId, line);
        Assert.DoesNotContain("/1", line);
        Assert.DoesNotContain("pilot", line, StringComparison.OrdinalIgnoreCase);
    }
}
