using System.Buffers.Binary;
using System.Net;
using System.Text;
using ServerInfinite.RelayFallback;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-12-10 IPv6 direct] The relay passes IPv6 candidates between cabs of a room (V6_GO) over its control
/// channel; older hooks and Ipv6Signal=false change nothing.</summary>
public class Ipv6DirectTests
{
    private static readonly byte[] Secret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly IPEndPoint Ep0 = new(IPAddress.Parse("203.0.113.1"), 50000), Ep1 = new(IPAddress.Parse("203.0.113.2"), 50000);
    // documentation-range-like but global-looking test addresses (3fff::/20 is the newer documentation prefix; 2001:db8 is refused on purpose)
    private static readonly byte[] A0 = IPAddress.Parse("3fff:0:1::10").GetAddressBytes(), A1 = IPAddress.Parse("3fff:0:2::20").GetAddressBytes();

    private static RelayMember M(int slot, uint node, string gip) =>
        new(slot, node, gip, 50000, "192.168.1." + (10 + slot), 48000, false, RelayHub.IsUnreachable(gip, 50000));

    private static (RelayHub H, ulong S, byte[] K0, byte[] K1) Room(bool signal = true)
    {
        var h = new RelayHub(Secret, new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093)) { Ipv6Signal = signal };
        Assert.True(h.EnsureHosted(88, new[] { M(0, 11, "203.0.113.1"), M(1, 12, "203.0.113.2") }, 10));
        var g0 = h.GrantText(88, 11, 10)!; var g1 = h.GrantText(88, 12, 10)!;
        static Dictionary<string, string> Kv(string g) => g.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => !l.StartsWith("peer=")).Select(l => l.Split('=', 2)).ToDictionary(x => x[0], x => x[1]);
        return (h, ulong.Parse(Kv(g0)["session"], System.Globalization.NumberStyles.HexNumber), Convert.FromHexString(Kv(g0)["key"]), Convert.FromHexString(Kv(g1)["key"]));
    }

    private static byte[] Hello6(byte[]? addr, ushort port, uint have = 0, bool punch = true)
    {
        if (addr == null) return new byte[] { (byte)(punch ? 1 : 0) };
        var p = new byte[RelayWire.Hello6Length];
        p[0] = (byte)((punch ? RelayWire.FlagCanPunch : 0) | RelayWire.FlagHasV6);
        addr.CopyTo(p, 1);
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(17), port);
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(19), have);
        return p;
    }

    private static byte[] PairKey(byte[] d, byte[] k)
    {
        var pad = RelayWire.GoPad(k, d);
        return Enumerable.Range(0, 16).Select(i => (byte)(d[RelayWire.Header + 26 + i] ^ pad[i])).ToArray();
    }

    [Fact]
    public void GlobalV6_SkipsTeredo6to4DocumentationAndNonGlobal()
    {
        Assert.True(RelayHub.IsGlobalV6(IPAddress.Parse("2a00:1::1").GetAddressBytes()));
        Assert.True(RelayHub.IsGlobalV6(IPAddress.Parse("2600:1::1").GetAddressBytes()));
        Assert.False(RelayHub.IsGlobalV6(IPAddress.Parse("2001:0:4136::1").GetAddressBytes()));   // Teredo
        Assert.False(RelayHub.IsGlobalV6(IPAddress.Parse("2002:c000:204::1").GetAddressBytes())); // 6to4
        Assert.False(RelayHub.IsGlobalV6(IPAddress.Parse("2001:db8::1").GetAddressBytes()));      // documentation
        Assert.False(RelayHub.IsGlobalV6(IPAddress.Parse("fe80::1").GetAddressBytes()));
        Assert.False(RelayHub.IsGlobalV6(IPAddress.Parse("fd00::1").GetAddressBytes()));
        Assert.False(RelayHub.IsGlobalV6(IPAddress.Parse("::1").GetAddressBytes()));
        Assert.False(RelayHub.IsGlobalV6(new byte[4]));
    }

    [Fact]
    public void BothCabsWithIpv6_GetOneV6GoEach_SamePairKey_PeerAddress_AnswerUnchanged()
    {
        var (h, s, k0, k1) = Room();
        var first = h.Handle(RelayWire.Build(RelayWire.Hello, 0, RelayWire.CtrlSlot, s, 1, Hello6(A0, 48001), k0), Ep0, 11);
        Assert.Single(first);                                               // nobody else has IPv6 yet: only the answer
        Assert.Equal(11, first[0].Data.Length - RelayWire.Overhead);        // the answer itself is unchanged
        var outQ = h.Handle(RelayWire.Build(RelayWire.Hello, 1, RelayWire.CtrlSlot, s, 1, Hello6(A1, 48002), k1), Ep1, 11.1);
        Assert.Equal(3, outQ.Count);                                        // answer + a V6_GO to each cab
        var gos = outQ.Where(o => RelayWire.Parse(o.Data)!.Value.Type == RelayWire.V6Go).ToList();
        Assert.Equal(2, gos.Count);
        var to0 = gos.Single(g => g.To.Equals(Ep0)).Data; var to1 = gos.Single(g => g.To.Equals(Ep1)).Data;
        Assert.True(RelayWire.Verify(to0, k0)); Assert.True(RelayWire.Verify(to1, k1));
        Assert.Equal(RelayWire.V6GoLength, to0.Length - RelayWire.Overhead);
        var p0 = to0.AsSpan(RelayWire.Header); var p1 = to1.AsSpan(RelayWire.Header);
        Assert.Equal(1, p0[0]); Assert.Equal(0, p1[0]);
        Assert.Equal(A1, p0.Slice(4, 16).ToArray()); Assert.Equal(48002, BinaryPrimitives.ReadUInt16BigEndian(p0[20..]));
        Assert.Equal(A0, p1.Slice(4, 16).ToArray()); Assert.Equal(48001, BinaryPrimitives.ReadUInt16BigEndian(p1[20..]));
        Assert.Equal(150, BinaryPrimitives.ReadUInt16BigEndian(p0[2..]));
        Assert.Equal(BinaryPrimitives.ReadUInt32BigEndian(p0[22..]), BinaryPrimitives.ReadUInt32BigEndian(p1[22..]));
        Assert.Equal(PairKey(to0, k0), PairKey(to1, k1));
        Assert.NotEqual(PairKey(to0, k0), to0.AsSpan(RelayWire.Header + 26, 16).ToArray());   // not in the clear
    }

    [Fact]
    public void V6Go_IsRepeatedUntilTheCabSaysItHasIt_AndIsTheSameCheck()
    {
        var (h, s, k0, k1) = Room();
        h.Handle(RelayWire.Build(RelayWire.Hello, 0, RelayWire.CtrlSlot, s, 1, Hello6(A0, 48001), k0), Ep0, 11);
        var a = h.Handle(RelayWire.Build(RelayWire.Hello, 1, RelayWire.CtrlSlot, s, 1, Hello6(A1, 48002), k1), Ep1, 11.1);
        var firstTo0 = a.Single(o => o.To.Equals(Ep0) && RelayWire.Parse(o.Data)!.Value.Type == RelayWire.V6Go).Data;
        // seat 0's next keepalive does not list seat 1 yet (the V6_GO was lost): it gets it again, same go id and key
        var again = h.Handle(RelayWire.Build(RelayWire.KeepAlive, 0, RelayWire.CtrlSlot, s, 2, Hello6(A0, 48001), k0), Ep0, 12);
        Assert.Equal(2, again.Count);
        var go = again.Single(o => RelayWire.Parse(o.Data)!.Value.Type == RelayWire.V6Go).Data;
        Assert.Equal(firstTo0.AsSpan(RelayWire.Header + 22, 4).ToArray(), go.AsSpan(RelayWire.Header + 22, 4).ToArray());
        Assert.Equal(PairKey(firstTo0, k0), PairKey(go, k0));
        // now it lists seat 1: only the answer
        Assert.Single(h.Handle(RelayWire.Build(RelayWire.KeepAlive, 0, RelayWire.CtrlSlot, s, 3, Hello6(A0, 48001, have: 2), k0), Ep0, 13));
    }

    [Fact]
    public void OlderHook_Ipv6DirectOff_OrSignalOff_NoV6Go()
    {
        var (h, s, k0, k1) = Room();
        h.Handle(RelayWire.Build(RelayWire.Hello, 0, RelayWire.CtrlSlot, s, 1, Hello6(A0, 48001), k0), Ep0, 11);
        Assert.Single(h.Handle(RelayWire.Build(RelayWire.Hello, 1, RelayWire.CtrlSlot, s, 1, Hello6(null, 0), k1), Ep1, 11.1)); // flags only
        Assert.Single(h.Handle(RelayWire.Build(RelayWire.KeepAlive, 1, RelayWire.CtrlSlot, s, 2, default, k1), Ep1, 12));        // oldest hook
        // a Teredo / documentation address is never passed on
        Assert.Single(h.Handle(RelayWire.Build(RelayWire.KeepAlive, 1, RelayWire.CtrlSlot, s, 3, Hello6(IPAddress.Parse("2001:db8::5").GetAddressBytes(), 48002), k1), Ep1, 13));
        var (off, s2, a0, a1) = Room(signal: false);
        off.Handle(RelayWire.Build(RelayWire.Hello, 0, RelayWire.CtrlSlot, s2, 1, Hello6(A0, 48001), a0), Ep0, 11);
        Assert.Single(off.Handle(RelayWire.Build(RelayWire.Hello, 1, RelayWire.CtrlSlot, s2, 1, Hello6(A1, 48002), a1), Ep1, 11.1));
    }

    [Fact]
    public void HolePunchFlagStillReadFromTheLongerPayload()
    {
        var (h, s, k0, k1) = Room();
        h.Handle(RelayWire.Build(RelayWire.Hello, 0, RelayWire.CtrlSlot, s, 1, Hello6(A0, 48001, punch: true), k0), Ep0, 11);
        var outQ = h.Handle(RelayWire.Build(RelayWire.Hello, 1, RelayWire.CtrlSlot, s, 1, Hello6(A1, 48002, punch: false), k1), Ep1, 11.1);
        var ack = outQ.Single(o => RelayWire.Parse(o.Data)!.Value.Type == RelayWire.HelloAck).Data;
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32BigEndian(ack.AsSpan(RelayWire.Header + 7)));   // only seat 0 can punch
    }

    [Fact]
    public void SessionEndLine_CountsOnly_NoAddresses()
    {
        var log = new List<string>();
        var h = new RelayHub(Secret, new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093)) { Log = log.Add, SessionMaxSeconds = 120 };
        Assert.True(h.EnsureHosted(89, new[] { M(0, 11, "203.0.113.1"), M(1, 12, "203.0.113.2") }, 10));
        var g0 = h.GrantText(89, 11, 10)!; var g1 = h.GrantText(89, 12, 10)!;
        static string V(string g, string k) => g.Split('\n').First(l => l.StartsWith(k + "=")).Split('=', 2)[1].Trim();
        var s = ulong.Parse(V(g0, "session"), System.Globalization.NumberStyles.HexNumber);
        h.Handle(RelayWire.Build(RelayWire.Hello, 0, RelayWire.CtrlSlot, s, 1, Hello6(A0, 48001), Convert.FromHexString(V(g0, "key"))), Ep0, 11);
        h.Handle(RelayWire.Build(RelayWire.Hello, 1, RelayWire.CtrlSlot, s, 1, Hello6(A1, 48002), Convert.FromHexString(V(g1, "key"))), Ep1, 11.1);
        h.EnsureHosted(90, new[] { M(0, 13, "203.0.113.3"), M(1, 14, "203.0.113.4") }, 500);   // expires the first session
        var end = Assert.Single(log, l => l.StartsWith("RELAY end room=89"));
        Assert.Contains("v6seats=2 v6pairs=1", end);
        Assert.DoesNotContain("3fff", end);
    }
}
