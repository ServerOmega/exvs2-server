using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// The matchmaker never sees MicroDupSendMs. Two cabs that report the same delay-settings fingerprint
// still share a room when one of them has second-send off, and every other netcode rule stays as it is.
public class MicroDupSendMatchTests
{
    private const string Profile = "n1-5a5a5a5a5a5a5a5a";
    private const string Other = "n1-0123456789abcdef";
    private const string Key = "aabbccddeeff00112233445566778899aabbccddeeff00112233445566778899";
    private const uint OneOnOne = 20, Mix = 23;
    private static readonly NetcodeStatus Good = new(Key, true, true, HookOk: true, ReaderOk: true);

    private uint _node = 9600;

    private static Client Cl(uint node)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"P{node}", LocId = $"L{node}", PrefCode = 13,
            GlobalIpaddress = "203.0.113.1", NatMappingType = NatMappingType.NmEndpointIndependent,
            NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private Request.EntryMatching Entry(uint world, uint am, uint? partnerAm = null)
    {
        var me = ++_node;
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(me), MatchingTimeout = 600,
            Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        if (partnerAm is uint p)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(++_node), Player = new Player { BanapassportAmId = p } });
        return e;
    }

    private static Matchmaker New(Dictionary<uint, string?> prints, Dictionary<uint, NetcodeStatus?>? status = null) =>
        new(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, NoCpuPartner = true,
            NetcodeProfileOf = am => prints.TryGetValue(am, out var v) ? v : null,
            NetcodeStatusOf = status == null ? null : am => status.TryGetValue(am, out var v) ? v : null,
        };

    [Fact]
    public void SameFingerprintStillMatchesWhenACabWouldHaveSecondSendOff()
    {
        // Both cabs report the same delay-settings fingerprint. The matchmaker has no second-send field,
        // so a cab with MicroDupSendMs=0 is queued and paired exactly like a cab that leaves it on.
        var mm = New(new() { [1] = Profile, [2] = Profile }, new() { [1] = Good, [2] = Good });
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 2);
        Assert.Equal(ErrorCode.Success, mm.Entry(a, 0));
        Assert.Equal(ErrorCode.Success, mm.Entry(b, 1));
        Assert.NotNull(mm.Check(a.Myclient.NodeId, 2).Room);
        Assert.Equal(0, mm.NetcodeBlocks);
        Assert.Equal(0, mm.NetcodeGateRefusals);
    }

    [Fact]
    public void MixMatchStillFormsWithTheSameFingerprint()
    {
        var mm = New(new() { [1] = Profile, [2] = Profile, [3] = Profile, [4] = Profile },
            new() { [1] = Good, [2] = Good, [3] = Good, [4] = Good });
        var es = new[] { Entry(Mix, 1), Entry(Mix, 2), Entry(Mix, 3), Entry(Mix, 4) };
        for (var i = 0; i < es.Length; i++) Assert.Equal(ErrorCode.Success, mm.Entry(es[i], 0));
        var r = mm.Check(es[0].Myclient.NodeId, 1).Room;
        Assert.NotNull(r);
        Assert.Equal(4, r!.Humans);
        Assert.Equal(0, mm.NetcodeBlocks);
    }

    [Fact]
    public void DifferentDelaySettingsAreStillKeptApart()
    {
        var mm = New(new() { [1] = Profile, [2] = Other }, new() { [1] = Good, [2] = Good });
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 2);
        mm.Entry(a, 0); mm.Entry(b, 1);
        for (var t = 2; t < 30; t += 3)
        {
            Assert.Null(mm.Check(a.Myclient.NodeId, t).Room);
            Assert.Null(mm.Check(b.Myclient.NodeId, t).Room);
        }
        Assert.True(mm.NetcodeBlocks > 0);
    }

    [Fact]
    public void NetcodeOffIsStillRefused()
    {
        var mm = New(new() { [1] = Profile }, new() { [1] = new NetcodeStatus(Key, true, false, HookOk: true, ReaderOk: true) });
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(Entry(OneOnOne, 1), 0));
        Assert.Equal(1, mm.NetcodeGateRefusals);
    }

    [Fact]
    public void FileChecksAreStillEnforced()
    {
        var mm = New(new() { [1] = Profile, [2] = Profile },
            new()
            {
                [1] = new NetcodeStatus(Key, true, true, HookOk: false, ReaderOk: true),
                [2] = new NetcodeStatus(Key, true, true, HookOk: true, ReaderOk: false),
            });
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(Entry(OneOnOne, 1), 0));
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(Entry(OneOnOne, 2), 0));
    }
}
