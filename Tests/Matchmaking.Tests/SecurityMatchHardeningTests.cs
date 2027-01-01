using ServerInfinite.Matchmaking;
using ServerInfinite.RelayFallback;
using Xunit;

namespace Matchmaking.Tests;

public class SecurityMatchHardeningTests
{
    [Fact]
    public void DeadReportQuorum_NeedsTwoReportersInAFourCabRoom_AndOneInATwoCabRoom()
    {
        var four = new Matchmaker.Room
        {
            RoomId = 1, Humans = 4,
            Clients = new[]
            {
                new Matchmaker.RoomClient(0, new nue.protocol.mms.Client { NodeId = 1, PcbSerial = "A" }),
                new Matchmaker.RoomClient(1, new nue.protocol.mms.Client { NodeId = 2, PcbSerial = "B" }),
                new Matchmaker.RoomClient(0, new nue.protocol.mms.Client { NodeId = 3, PcbSerial = "C" }),
                new Matchmaker.RoomClient(1, new nue.protocol.mms.Client { NodeId = 4, PcbSerial = "D" }),
            },
        };
        Assert.False(Matchmaker.DeadReportHasQuorum(four, new RelayDeadReport(1, 0, new[] { (1, 1) }, 1)));
        Assert.True(Matchmaker.DeadReportHasQuorum(four, new RelayDeadReport(1, 2, new[] { (1, 2) }, 1)));

        var two = new Matchmaker.Room
        {
            RoomId = 2, Humans = 2,
            Clients = new[]
            {
                new Matchmaker.RoomClient(0, new nue.protocol.mms.Client { NodeId = 1, PcbSerial = "A" }),
                new Matchmaker.RoomClient(0, new nue.protocol.mms.Client { NodeId = 2, PcbSerial = "B" }),
            },
        };
        Assert.True(Matchmaker.DeadReportHasQuorum(two, new RelayDeadReport(2, 0, new[] { (1, 1) }, 1)));
    }

    [Fact]
    public void Grant_OmitsSidekeyByDefault_AndAddsItOnlyWhenTheRoomOptsIn()
    {
        var secret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        var members = new[]
        {
            new RelayMember(0, 11, "203.0.113.1", 50000, "192.168.1.11", 48000, false, false),
            new RelayMember(1, 12, "203.0.113.2", 50000, "192.168.1.12", 48000, false, false),
        };
        var plain = new RelayHub(secret, new System.Net.IPEndPoint(System.Net.IPAddress.Parse("198.51.100.1"), 28093));
        Assert.True(plain.EnsureHosted(9, members, 10));
        plain.SetSideChannel(9, true);   // ignored while the operator option is off
        var old = plain.GrantText(9, 11, 10)!;
        Assert.DoesNotContain("sidekey=", old);
        Assert.DoesNotContain("sck=", old);
        Assert.Contains("key=", old);

        var hub = new RelayHub(secret, new System.Net.IPEndPoint(System.Net.IPAddress.Parse("198.51.100.1"), 28093)) { SideChannelKey = true };
        Assert.True(hub.EnsureHosted(9, members, 10));
        Assert.DoesNotContain("sidekey=", hub.GrantText(9, 11, 10)!);   // room not marked yet
        hub.SetSideChannel(9, true);
        var g = hub.GrantText(9, 11, 10)!;
        var kv = g.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => !l.StartsWith("peer="))
            .Select(l => l.Split('=', 2)).ToDictionary(x => x[0], x => x[1]);
        Assert.Equal(32, kv["sidekey"].Length);
        Assert.Equal(kv["sidekey"], kv["sidekey"].ToLowerInvariant());
        Assert.Matches("^[0-9a-f]{32}$", kv["sidekey"]);
        Assert.Equal(Convert.ToHexString(RelayHub.DeriveSideChannelKey(secret, ulong.Parse(kv["session"], System.Globalization.NumberStyles.HexNumber))).ToLowerInvariant(), kv["sidekey"]);
        Assert.Equal(kv["sidekey"], hub.GrantText(9, 12, 10)!.Split('\n').First(l => l.StartsWith("sidekey="))[8..]);
    }

    [Fact]
    public void QueueCap_RefusesANewSearchWhenFull()
    {
        var mm = new Matchmaker(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1) { StaleAfter = 1e6, MaxQueueUnits = 1, NoCpuPartner = true };
        nue.protocol.mms.Request.EntryMatching Solo(uint n)
        {
            var c = new nue.protocol.mms.Client
            {
                NodeId = n, PcbSerial = "P" + n, LocId = "L" + n, PrefCode = 13,
                NatMappingType = nue.protocol.mms.NatMappingType.NmEndpointIndependent,
                NatFilteringType = nue.protocol.mms.NatFilteringType.NfEndpointIndependent,
            };
            c.Properties.Add(new nue.protocol.mms.Client.Property { PropertyId = 0, PropertyValue = "Y" });
            var e = new nue.protocol.mms.Request.EntryMatching
            {
                ApplyId = 1, Myclient = c, MatchingTimeout = 150,
                Myplayer = new nue.protocol.mms.Player { BanapassportAmId = n },
                World = new nue.protocol.mms.World { MuchaGameId = "GIB1", Version = 1, WorldId = 20 },
            };
            e.Myplayer.Parameters.Add(new nue.protocol.mms.Player.Parameter { AttributeId = 1, parameter = 0 });
            return e;
        }
        Assert.Equal(nue.protocol.mms.ErrorCode.Success, mm.Entry(Solo(1), 0));
        Assert.Equal(nue.protocol.mms.ErrorCode.ErrMatchCondition, mm.Entry(Solo(2), 1));
    }
}
