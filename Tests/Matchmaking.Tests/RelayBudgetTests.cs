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
        r.H = new RelayHub(Secret, new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093)) { PacketsPerSecondPerLeg = pps, BytesPerSecondPerLeg = bps, Log = r.Log.Add };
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
}
