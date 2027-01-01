using System.Buffers.Binary;
using System.Net;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.RelayFallback;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>
/// [2026-12-09 fast room fail] A solo cab that left a loading room is never handed it again, and a hook's DEAD report through
/// the relay drops the room at once (benching the seat only when two different cabs of the room name it).
/// </summary>
public class FastRoomFailTests
{
    private const uint Mix = 23;
    private const uint X = 2001, A = 2002, B = 2003, C = 2004;
    private static readonly byte[] Secret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private static Request.EntryMatching Entry(uint node, uint apply)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"PCB{node}", LocId = "JPN0JPN1", PrefCode = 1, GlobalIpaddress = $"203.0.113.{node % 250}",
            LocalIpaddress = $"192.168.1.{node % 250}", LocalPort = 48000, GlobalPort = 48000,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = c, MatchingTimeout = 150, SeqNum = 1, CreateRoomFlag = 1,
            Myplayer = new Player { BanapassportAmId = node },
            World = new World { MuchaGameId = "GIB1", Version = 106547, WorldId = Mix }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 3 });
        return e;
    }

    private sealed class Sim
    {
        public readonly Matchmaker Mm;
        public readonly List<string> Log = new();
        public readonly RelayHub Hub;
        public double T = 100;
        private readonly Dictionary<uint, uint> _apply = new();
        private readonly Dictionary<int, uint> _seq = new();

        public Sim(bool release = true, bool reports = true, double bench = 15)
        {
            Hub = new RelayHub(Secret, new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093));
            Mm = new Matchmaker(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
            {
                StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3, NoCpuPartner = true, RoomEndLog = true,
                PairSearchLog = true, BenchSeconds = bench, BenchStrikes = 3, BenchWindowSeconds = 1800, RoomFailSeconds = 60,
                ReleaseRoomOnReentry = release, DeadSeatReports = reports, Log = Log.Add,
            };
            Mm.RelayClock = () => T;
            Mm.Relay = Hub;
        }

        public uint Apply(uint n) => _apply[n] = _apply.GetValueOrDefault(n) + 1;

        public Matchmaker.Room Form(uint[] fetch)
        {
            foreach (var n in new[] { X, A, B, C }) Assert.Equal(ErrorCode.Success, Mm.Entry(Entry(n, Apply(n)), T));
            var r = Mm.Check(X, T + 0.5).Room;
            Assert.True(r != null, string.Join("\n", Log.TakeLast(20)));
            Assert.Equal(4, r!.Humans);
            foreach (var n in fetch) Assert.Equal(r.RoomId, Mm.Check(n, T + 1).Room!.RoomId);
            return r;
        }

        public int SlotOf(Matchmaker.Room r, uint node) => r.Clients.Select((c, i) => (c, i)).First(x => x.c.Client.NodeId == node).i;

        private (ulong Session, byte[] Key) Seat(Matchmaker.Room r, uint node)
        {
            var g = Hub.GrantText(r.RoomId, node, T)!;
            var kv = g.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => !l.StartsWith("peer="))
                .Select(l => l.Split('=', 2)).ToDictionary(x => x[0], x => x[1]);
            return (ulong.Parse(kv["session"], System.Globalization.NumberStyles.HexNumber), Convert.FromHexString(kv["key"]));
        }

        /// <summary><paramref name="from"/>'s hook says it can't hear <paramref name="dead"/>; returns the relay's answers.</summary>
        public List<(byte[] Data, IPEndPoint To)> Dead(Matchmaker.Room r, uint from, uint[] dead, int reason = RelayWire.DeadRelaySilent,
            byte[]? key = null)
        {
            var (s, k) = Seat(r, from);
            var slot = SlotOf(r, from);
            uint mask = 0;
            foreach (var d in dead) mask |= 1u << SlotOf(r, d);
            var p = new byte[RelayWire.DeadLength];
            BinaryPrimitives.WriteUInt32BigEndian(p, mask);
            p[4] = (byte)reason;
            var seq = _seq[slot] = _seq.GetValueOrDefault(slot) + 1;
            return Hub.Handle(RelayWire.Build(RelayWire.Dead, slot, RelayWire.CtrlSlot, s, seq, p, key ?? k),
                new IPEndPoint(IPAddress.Parse("203.0.113.7"), 50000 + slot), T);
        }
    }

    [Fact]
    public void Defaults_matchmaker_off_config_on()
    {
        var mm = new Matchmaker(3, true, 15, 1);
        Assert.False(mm.ReleaseRoomOnReentry);
        Assert.False(mm.DeadSeatReports);
        var cfg = new OnlineMatchingConfigurations();
        Assert.True(cfg.ReleaseRoomOnReentry);
        Assert.True(cfg.DeadSeatReports);
        Assert.Equal(2, cfg.DeadSeatBenchReporters);
        Assert.Equal(12, RelayWire.Dead);
    }

    [Fact]
    public void SoloReentry_OutOfALoadingRoomItFetched_IsNeverHandedThatRoomAgain()
    {
        var s = new Sim();
        var r = s.Form(new[] { X, A, B, C });
        s.T += 18;   // the game gave up connecting and searches again
        Assert.Equal(ErrorCode.Success, s.Mm.Entry(Entry(X, s.Apply(X)), s.T));
        Assert.Contains(s.Log, l => l.StartsWith("PAIR-SEARCH release-room-on-reentry") && l.Contains($"room={r.RoomId}") && l.Contains($"node={X}"));
        Assert.DoesNotContain(s.Log, l => l.StartsWith("PAIR-SEARCH reject-reentry"));
        Assert.NotEqual(r.RoomId, s.Mm.Check(X, s.T + 0.1).Room?.RoomId ?? 0);
        // the others leave it too: none of them is kept in it
        foreach (var n in new[] { A, B, C })
        {
            s.Mm.Entry(Entry(n, s.Apply(n)), s.T + 1);
            Assert.NotEqual(r.RoomId, s.Mm.Check(n, s.T + 1.1).Room?.RoomId ?? 0);
        }
        Assert.DoesNotContain(s.Log, l => l.StartsWith("PAIR-SEARCH reject-reentry"));
    }

    [Fact]
    public void ReleaseOff_KeepsTheOldBehavior()
    {
        var s = new Sim(release: false);
        var r = s.Form(new[] { X, A, B, C });
        s.T += 18;
        s.Mm.Entry(Entry(X, s.Apply(X)), s.T);
        Assert.Contains(s.Log, l => l.StartsWith("PAIR-SEARCH reject-reentry") && l.Contains($"room={r.RoomId}"));
        Assert.Equal(r.RoomId, s.Mm.Check(X, s.T + 0.1).Room!.RoomId);
    }

    [Fact]
    public void DeadReport_DropsTheRoom_AnsweredWithTheMask_UnfetchedCabSearchesAgain_OneReporterBenchesNobody()
    {
        var s = new Sim();
        var r = s.Form(new[] { X, A, B });   // C never fetched it
        s.T += 6;
        var ans = Assert.Single(s.Dead(r, A, new[] { X }));
        s.Dead(r, B, new[] { X });
        var h = RelayWire.Parse(ans.Data)!.Value;
        Assert.Equal((RelayWire.Dead, (int)RelayWire.CtrlSlot, s.SlotOf(r, A)), (h.Type, h.Src, h.Dst));
        Assert.Equal(1u << s.SlotOf(r, X), BinaryPrimitives.ReadUInt32BigEndian(ans.Data.AsSpan(RelayWire.Header)));
        Assert.Contains(s.Log, l => l.StartsWith("ROOM-DEAD room=") && l.Contains($"room={r.RoomId}") && l.Contains("room dropped"));
        Assert.Contains(s.Log, l => l.StartsWith("ROOM-DEAD requeue") && l.Contains($"{C}"));
        Assert.Equal(1, s.Mm.DeadRoomCount);
        // two reporters drop the room; benching still needs two first-hand names of the same seat
        Assert.Contains(s.Log, l => l.StartsWith("BENCH add"));
        // the cab that never fetched it is not handed the dead room
        Assert.NotEqual(r.RoomId, s.Mm.Check(C, s.T + 0.1).Room?.RoomId ?? 0);
        // a re-entering cab is not kept in it either
        s.Mm.Entry(Entry(A, s.Apply(A)), s.T + 1);
        Assert.NotEqual(r.RoomId, s.Mm.Check(A, s.T + 1.1).Room?.RoomId ?? 0);
        Assert.DoesNotContain(s.Log, l => l.StartsWith("PAIR-SEARCH reject-reentry"));
    }

    [Fact]
    public void TwoReporters_BenchTheSeatTheyCantHear_Once()
    {
        var s = new Sim();
        var r = s.Form(new[] { X, A, B, C });
        s.T += 6;
        s.Dead(r, A, new[] { X });
        s.Dead(r, A, new[] { X });                 // the same reporter again: nothing new
        Assert.DoesNotContain(s.Log, l => l.StartsWith("BENCH add"));
        s.Dead(r, B, new[] { X }, RelayWire.DeadWentSilent);
        var add = Assert.Single(s.Log, l => l.StartsWith("BENCH add"));
        Assert.Contains($"node={X} ", add);
        Assert.Contains("2 cabs in the room could not hear it", add);
        Assert.Contains("held out of matching for 15s", add);
        s.Dead(r, C, new[] { X });                 // a third: already benched
        Assert.Single(s.Log, l => l.StartsWith("BENCH add"));
        Assert.Equal(1, s.Mm.BenchCount);
        Assert.Equal(1, s.Mm.DeadRoomCount);
        Assert.DoesNotContain(s.Log, l => (l.StartsWith("ROOM-DEAD") || l.StartsWith("BENCH add")) &&
                                          System.Text.RegularExpressions.Regex.IsMatch(l, @"(203\.0\.113|198\.51\.100)\.\d"));   // no full addresses in these lines
    }

    [Fact]
    public void Reports_NeedTheSeatsOwnKey_ARealOtherSeat_AndTheSetting()
    {
        var s = new Sim();
        var r = s.Form(new[] { X, A, B, C });
        s.T += 6;
        Assert.Empty(s.Dead(r, A, new[] { X }, key: new byte[16]));           // forged
        Assert.True(s.Hub.BadMac >= 1);
        Assert.Single(s.Dead(r, A, new[] { A }));                             // itself: answered with an empty mask, nothing done
        Assert.DoesNotContain(s.Log, l => l.StartsWith("ROOM-DEAD"));

        var off = new Sim(reports: false);
        var r2 = off.Form(new[] { X, A, B, C });
        off.T += 6;
        off.Dead(r2, A, new[] { X });
        off.Dead(r2, B, new[] { X });
        Assert.DoesNotContain(off.Log, l => l.StartsWith("ROOM-DEAD") || l.StartsWith("BENCH add"));
        Assert.Equal(r2.RoomId, off.Mm.Check(X, off.T).Room!.RoomId);
    }

    [Fact]
    public void BenchOff_ReportsStillDropTheRoom()
    {
        var s = new Sim(bench: 0);
        var r = s.Form(new[] { X, A, B, C });
        s.T += 6;
        s.Dead(r, A, new[] { X });
        s.Dead(r, B, new[] { X });
        Assert.Contains(s.Log, l => l.StartsWith("ROOM-DEAD") && l.Contains("room dropped"));
        Assert.DoesNotContain(s.Log, l => l.StartsWith("BENCH add"));
    }
}
