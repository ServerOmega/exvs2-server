using System.Net;
using ServerInfinite.RelayFallback;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-12-09 relay budget] A seat that relays to several peers gets one forwarding budget per peer; control datagrams
/// have their own; dropped datagrams are counted and logged without addresses.</summary>
public class RelayBudgetTests
{
    private static readonly byte[] Secret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static RelayMember M(int slot, uint node, string gip) => new(slot, node, gip, 50000, "192.168.1." + (10 + slot), 48000, false, false);
    private static ulong SessionOf(string g) => ulong.Parse(g.Split('\n').First(l => l.StartsWith("session=")).Split('=')[1], System.Globalization.NumberStyles.HexNumber);
    private static byte[] KeyOf(string g) => Convert.FromHexString(g.Split('\n').First(l => l.StartsWith("key=")).Split('=')[1]);
    private static IPEndPoint Ep(int seat) => new(IPAddress.Parse("203.0.113." + (seat + 1)), 1000 + seat);

    private sealed class Room
    {
        public RelayHub H = null!; public ulong S; public byte[][] K = new byte[4][];
        public List<string> Log = new();
        public uint[] Seq = new uint[4];
        public uint Next(int seat) => ++Seq[seat];
        public int Data(int src, int dst, double t, int payload = 100) =>
            H.Handle(RelayWire.Build(RelayWire.Data, src, dst, S, Next(src), new byte[payload], K[src]), Ep(src), t).Count;
        public int Hello(int seat, double t, int type = RelayWire.Hello) =>
            H.Handle(RelayWire.Build(type, seat, RelayWire.CtrlSlot, S, Next(seat), new byte[] { 0 }, K[seat]), Ep(seat), t).Count;
    }

    private static Room Make(int pps = 30, int bps = 1 << 20, double now = 0)
    {
        var r = new Room();
        r.H = new RelayHub(Secret, new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093)) { PacketsPerSecondPerLeg = pps, BytesPerSecondPerLeg = bps, Log = r.Log.Add, ForwardData = true };
        Assert.True(r.H.EnsureHosted(9, Enumerable.Range(0, 4).Select(i => M(i, (uint)(20 + i), "203.0.113." + (i + 1))).ToArray(), now));
        for (var i = 0; i < 4; i++)
        {
            var g = r.H.GrantText(9, (uint)(20 + i), now)!;
            r.S = SessionOf(g); r.K[i] = KeyOf(g);
        }
        for (var i = 0; i < 4; i++) Assert.Equal(1, r.Hello(i, now));   // everyone registered
        return r;
    }

    [Fact]
    public void Defaults_ArePerPeer300PacketsAnd96KB()
    {
        var h = new RelayHub(Secret, null);
        Assert.Equal(300, h.PacketsPerSecondPerLeg);
        Assert.Equal(96 * 1024, h.BytesPerSecondPerLeg);
    }

    [Fact]
    public void ASeatRelayingToThreePeers_GetsABudgetPerPeer()
    {
        var r = Make(pps: 30);
        int to1 = 0, to2 = 0, to3 = 0;
        for (var i = 1; i <= 100; i++)
        {
            var t = 0.001 * i;
            to1 += r.Data(0, 1, t); to2 += r.Data(0, 2, t); to3 += r.Data(0, 3, t);
        }
        Assert.InRange(to1, 30, 33); Assert.InRange(to2, 30, 33); Assert.InRange(to3, 30, 33);   // 90+ forwarded, not 30 for the whole seat
    }

    [Fact]
    public void ABusyPeerBucket_DoesNotStarveTheOthers()
    {
        var r = Make(pps: 30);
        for (var i = 1; i <= 200; i++) r.Data(0, 1, 0.0001 * i);   // peer 1's budget is gone
        Assert.Equal(1, r.Data(0, 2, 0.03));                        // peer 2's is untouched
        Assert.Equal(1, r.Data(0, 3, 0.03));
    }

    [Fact]
    public void BytesPerPeer_AreLimitedToo()
    {
        var r = Make(pps: 1000, bps: 10_000);
        var sent = 0;
        for (var i = 1; i <= 100; i++) sent += r.Data(0, 1, 0.001 * i, payload: 500);   // 524 bytes each: about 19 fit in a second
        Assert.InRange(sent, 18, 20);
    }

    [Fact]
    public void HelloAndKeepAlive_AreNotStarvedByDataOverTheBudget_ButHaveABoundOfTheirOwn()
    {
        var r = Make(pps: 30);
        for (var i = 1; i <= 300; i++) r.Data(0, 1, 0.0001 * i);   // the seat is far over budget toward peer 1
        Assert.Equal(1, r.Hello(0, 0.05));
        Assert.Equal(1, r.Hello(0, 0.06, RelayWire.KeepAlive));
        var acks = 0;
        for (var i = 0; i < 500; i++) acks += r.Hello(1, 0.1 + 0.0001 * i);   // a flood of HELLOs is bounded
        Assert.InRange(acks, 1, RelayHub.ControlPacketsPerSecond + 2);
    }

    [Fact]
    public void Drops_AreCounted_OneThrottledWarningPerSeatPerTenSeconds_AndTheEndLineCarriesCounts()
    {
        var r = Make(pps: 30);
        var fwd = 0;
        for (var i = 1; i <= 500; i++) fwd += r.Data(0, 1, 0.0001 * i);       // 500 in 50 ms, about 30 pass
        for (var i = 1; i <= 100; i++) r.Data(2, 3, 0.6 + 0.0001 * i);        // seat 2 is over its budget too
        Assert.InRange(fwd, 30, 33);
        var warn = r.Log.Where(l => l.StartsWith("RELAY throttled")).ToList();
        Assert.Equal(2, warn.Count);                                          // one per seat, not one per datagram
        Assert.Contains("room=9 seat=0 to=1 dropped=", warn[0]);
        Assert.Contains("room=9 seat=2 to=3 dropped=", warn[1]);
        for (var i = 1; i <= 100; i++) r.Data(0, 1, 5 + 0.001 * i);           // still inside the 10 s: no new line
        Assert.Equal(2, r.Log.Count(l => l.StartsWith("RELAY throttled")));
        for (var i = 1; i <= 100; i++) r.Data(0, 1, 11 + 0.001 * i);          // after 10 s: one more
        Assert.Equal(3, r.Log.Count(l => l.StartsWith("RELAY throttled")));
        r.H.Sweep(5000);
        var end = r.Log.Single(l => l.StartsWith("RELAY end"));
        Assert.Matches(@"dropped=\d+ throttled=\d+ dropped-by-seat=0:\d+,2:\d+", end);
        var thr = int.Parse(System.Text.RegularExpressions.Regex.Match(end, @"throttled=(\d+)").Groups[1].Value);
        Assert.True(thr > 600);
        Assert.DoesNotContain("203.0.113", string.Join('\n', r.Log));        // seats and counts only, no addresses
        Assert.DoesNotContain("198.51.100", string.Join('\n', r.Log));
    }

    [Fact]
    public void ACleanRoom_EndsWithZeroDrops()
    {
        var r = Make(pps: 300);
        for (var i = 1; i <= 50; i++) { r.Data(0, 1, 0.01 * i); r.Data(1, 0, 0.01 * i); }
        r.H.Sweep(5000);
        Assert.Contains("dropped=0 throttled=0", r.Log.Single(l => l.StartsWith("RELAY end")));
        Assert.DoesNotContain("dropped-by-seat", r.Log.Single(l => l.StartsWith("RELAY end")));
        Assert.DoesNotContain(r.Log, l => l.StartsWith("RELAY throttled"));
    }

    private static string Counters(Room r, string budget, int seat = 0, string phase = "checkpoint") =>
        Assert.Single(r.Log, l => l.StartsWith($"RELAY counters room=9 phase={phase} ") &&
            l.Contains($" seat={seat} {budget} "));

    private static long Field(string line, string name) =>
        long.Parse(System.Text.RegularExpressions.Regex.Match(line, $@"\b{name}=(\d+)").Groups[1].Value);

    [Theory]
    [InlineData(2, 1_000_000, "PACKETS_ONLY", "packetsOnly")]
    [InlineData(100, 248, "BYTES_ONLY", "bytesOnly")]
    [InlineData(2, 248, "BOTH", "both")]
    public void Rejection_identifies_the_actual_exhausted_buckets_without_debiting_them(
        int pps, int bps, string reason, string counter)
    {
        var r = Make(pps, bps, now: 1);
        Assert.Equal(1, r.Data(0, 1, 1));
        Assert.Equal(1, r.Data(0, 1, 1));
        Assert.Equal(0, r.Data(0, 1, 1));
        var warning = Assert.Single(r.Log, l => l.StartsWith("RELAY throttled"));
        Assert.Contains($"reason={reason} ", warning);
        Assert.Contains("datagramBytes=124", warning);
        Assert.Contains($"pps={pps} bps={bps}", warning);
        Assert.Contains("packetsLeft=", warning);
        Assert.Contains("bytesLeft=", warning);
        Assert.Equal(1, r.Data(0, 1, 1.5)); // failed admission did not spend the refilled tokens
        r.H.Checkpoint(9, "ended");
        var counts = Counters(r, "budget=data to=1");
        Assert.Equal(1, Field(counts, counter));
        Assert.Equal(1, Field(counts, "packetsOnly") + Field(counts, "bytesOnly") + Field(counts, "both"));
        Assert.Equal(3, Field(counts, "forwarded"));
        Assert.Equal(372, Field(counts, "forwardedBytes"));
        Assert.Equal(124, Field(counts, "droppedBytes"));
    }

    [Fact]
    public void Reasons_and_bytes_are_separate_for_each_direction_and_for_control()
    {
        var r = Make(pps: 2, bps: 1_000_000, now: 1);
        Assert.Equal(1, r.Data(0, 1, 1));
        Assert.Equal(1, r.Data(0, 1, 1));
        Assert.Equal(0, r.Data(0, 1, 1));
        Assert.Equal(1, r.Data(0, 2, 1));
        Assert.Equal(1, r.Data(1, 0, 1));
        for (var i = 0; i < RelayHub.ControlPacketsPerSecond - 1; i++)
            Assert.Equal(1, r.Hello(0, 1));
        Assert.Equal(0, r.Hello(0, 1));
        r.H.Checkpoint(9, "ended");
        Assert.Equal(1, Field(Counters(r, "budget=data to=1"), "packetsOnly"));
        Assert.DoesNotContain(r.Log, l => l.StartsWith("RELAY counters") && l.Contains("budget=data to=2"));
        Assert.DoesNotContain(r.Log, l => l.StartsWith("RELAY counters") && l.Contains("seat=1 "));
        Assert.Equal(4, Field(Assert.Single(r.Log, l => l.StartsWith("RELAY totals")), "forwarded"));
        var control = Counters(r, "budget=control");
        Assert.Equal(1, Field(control, "packetsOnly"));
        Assert.Equal(25, Field(control, "droppedBytes"));
        Assert.Equal(50 * 35, Field(control, "queuedEgressBytes")); // ACK wire size, not the incoming HELLO size
        // The per-seat warning cadence is unchanged, even when another budget in that seat then fails.
        Assert.Single(r.Log, l => l.StartsWith("RELAY throttled"));
    }

    [Fact]
    public void Accounting_distinguishes_admission_forwarding_replay_and_other_drops()
    {
        var r = Make(pps: 1000, now: 1);
        var packet = RelayWire.Build(RelayWire.Data, 0, 1, r.S, r.Next(0), new byte[100], r.K[0]);
        Assert.Single(r.H.Handle(packet, Ep(0), 1));
        Assert.Empty(r.H.Handle(packet, Ep(0), 1)); // authenticated replay
        var forged = (byte[])packet.Clone();
        forged[^1] ^= 1;
        Assert.Empty(r.H.Handle(forged, Ep(0), 1)); // no authenticated-seat attribution
        Assert.Equal(0, r.Data(0, 0, 1, payload: 20)); // admitted, invalid self destination
        var probe = RelayWire.Build(RelayWire.Probe, 0, RelayWire.CtrlSlot, r.S, r.Next(0), Array.Empty<byte>(), r.K[0]);
        Assert.True(r.H.HandleProbe(probe, Ep(0), 1));
        Assert.False(r.H.HandleProbe(probe, Ep(0), 1));
        r.H.Checkpoint(9, "ended");
        var data = Counters(r, "budget=data to=1");
        Assert.Equal(2, Field(data, "authenticated"));
        Assert.Equal(248, Field(data, "authenticatedBytes"));
        Assert.Equal(1, Field(data, "admitted"));
        Assert.Equal(124, Field(data, "admittedBytes"));
        Assert.Equal(1, Field(data, "forwarded"));
        Assert.Equal(124, Field(data, "forwardedBytes"));
        Assert.Equal(1, Field(data, "replay"));
        Assert.Equal(124, Field(data, "droppedBytes"));
        var invalid = Counters(r, "budget=data to=0");
        Assert.Equal(44, Field(invalid, "admittedBytes"));
        Assert.Equal(44, Field(invalid, "droppedBytes"));
        Assert.Equal(1, Field(invalid, "other"));
        Assert.Equal(0, Field(invalid, "forwarded"));
        var control = Counters(r, "budget=control");
        Assert.Equal(3, Field(control, "authenticated")); // HELLO, PROBE, replayed PROBE
        Assert.Equal(49, Field(control, "admittedBytes"));
        Assert.Equal(24, Field(control, "droppedBytes"));
        Assert.Equal(1, Field(control, "replay"));
        Assert.Equal(35, Field(control, "queuedEgressBytes"));
    }

    [Fact]
    public void Checkpoint_is_once_only_under_concurrency_and_does_not_end_forwarding()
    {
        var r = Make(now: 1);
        Assert.Equal(1, r.Data(0, 1, 1));
        Parallel.For(0, 100, _ => r.H.Checkpoint(9, "ended"));
        Assert.Single(r.Log, l => l.StartsWith("RELAY checkpoint"));
        Assert.Equal(1, r.H.SessionCount);
        Assert.Equal(1, Field(Assert.Single(r.Log, l => l.StartsWith("RELAY totals")), "forwarded"));
        Assert.DoesNotContain(r.Log, l => l.StartsWith("RELAY counters"));
        Assert.Equal(1, r.Data(0, 1, 2));
        r.H.Sweep(5000);
        r.H.Sweep(5001);
        r.H.Checkpoint(9, "ended");
        Assert.Single(r.Log, l => l.StartsWith("RELAY end"));
        Assert.Equal(2, Field(Assert.Single(r.Log, l => l.StartsWith("RELAY totals") && l.Contains("phase=final")), "forwarded"));
        Assert.Contains("final=false cumulative=true", Assert.Single(r.Log, l => l.StartsWith("RELAY checkpoint")));
        Assert.Contains("final=true cumulative=true", Assert.Single(r.Log, l => l.StartsWith("RELAY end")));
        Assert.Equal(0, r.H.SessionCount);
        var all = string.Join('\n', r.Log);
        Assert.DoesNotContain("203.0.113", all);
        Assert.DoesNotContain("198.51.100", all);
        Assert.DoesNotContain(Convert.ToHexString(r.K[0]), all, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Partial_drop_checkpoint_can_be_upgraded_without_spam_or_stopping_the_room()
    {
        var r = Make(now: 1);
        r.Data(0, 1, 1);
        r.H.Checkpoint(9, "drop");
        r.H.Checkpoint(9, "drop");
        Assert.Equal(1, r.Data(0, 1, 2));
        r.H.Checkpoint(9, "failed");
        r.H.Checkpoint(9, "dead"); // a weaker observation must not obscure the outcome
        r.H.Checkpoint(9, "played");
        r.H.Checkpoint(9, "failed");
        var checkpoints = r.Log.Where(l => l.StartsWith("RELAY checkpoint")).ToArray();
        Assert.Equal(3, checkpoints.Length);
        Assert.Contains("reason=drop ", checkpoints[0]);
        Assert.Contains("reason=failed ", checkpoints[1]);
        Assert.Contains("reason=played ", checkpoints[2]);
        Assert.All(checkpoints, l => Assert.Contains("final=false", l));
        Assert.Equal(1, r.H.SessionCount);
        Assert.DoesNotContain(r.Log, l => l.StartsWith("RELAY counters"));
        Assert.Equal(3, r.Log.Count(l => l.StartsWith("RELAY totals")));
        r.H.Sweep(5000);
        Assert.Equal(2, Field(Assert.Single(r.Log, l => l.StartsWith("RELAY totals") && l.Contains("phase=final")), "forwarded"));
    }

    [Theory]
    [InlineData("dead")]
    [InlineData("drop")]
    [InlineData("noshow")]
    [InlineData("played")]
    [InlineData("failed")]
    [InlineData("ended")]
    public void Checkpoint_logs_the_actual_cause(string cause)
    {
        var r = Make(now: 1);
        r.H.Checkpoint(9, cause);
        Assert.Contains($"reason={cause} ", Assert.Single(r.Log, l => l.StartsWith("RELAY checkpoint")));
    }
}
