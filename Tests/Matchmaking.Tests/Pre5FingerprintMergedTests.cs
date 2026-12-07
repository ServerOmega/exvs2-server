using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-07 pre.5] Client 0.1.0-pre.5's shared netcode profile also compares as the pre.6 shared profile, so pre.5 players are
// matched with pre.3/pre.4 (no fingerprint), pre.6 and pre.7 (ExactMath on or off). Other (edited) profiles still need an exact
// match. Fake entries only.
public class Pre5FingerprintMergedTests
{
    private const string Pre5 = NetcodeFingerprint.Pre5Shared;
    private const string On = NetcodeFingerprint.Pre7SharedExactMathOn;
    private const string Off = NetcodeFingerprint.Pre7SharedExactMathOff;
    private const string Pre6 = NetcodeFingerprint.Pre6Shared;
    private const string Edited = "n1-0123456789abcdef";
    private const uint OneOnOne = 20, Mix = 23, ClassSolo = 13, ClassTeam = 14;

    private uint _node = 9700;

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

    private Request.EntryMatching Entry(uint world, uint am, uint? partnerAm = null, long attr2 = 0)
    {
        var me = ++_node;
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(me), MatchingTimeout = 600,
            Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = attr2 });
        if (partnerAm is uint p)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(++_node), Player = new Player { BanapassportAmId = p } });
        return e;
    }

    private static Matchmaker New(Dictionary<uint, string?> prints) =>
        new(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, NoCpuPartner = true,
            NetcodeProfileOf = am => prints.TryGetValue(am, out var v) ? v : null,
        };

    private static Dictionary<uint, string?> P(params (uint Am, string? Fp)[] xs)
    {
        var d = new Dictionary<uint, string?>();
        foreach (var (am, fp) in xs) if (fp != null) d[am] = fp;
        return d;
    }

    private bool OneOnOnePairs(string? a, string? b, out Matchmaker mm)
    {
        mm = New(P((1, a), (2, b)));
        var ea = Entry(OneOnOne, 1); var eb = Entry(OneOnOne, 2);
        mm.Entry(ea, 0); mm.Entry(eb, 1);
        for (var t = 2; t < 30; t += 3)
            if (mm.Check(ea.Myclient.NodeId, t).Room != null) return true;
        return false;
    }

    [Fact]
    public void Pre5ValueIsTheOneFromThePre5Client() => Assert.Equal("n1-aaf61b1ad1ca268f", Pre5);

    [Theory]
    [InlineData(Pre5, Pre6)]
    [InlineData(On, Pre6)]
    [InlineData(Off, Pre6)]
    [InlineData(Edited, Edited)]
    [InlineData(null, null)]
    public void MapsOnlyTheKnownSharedValues(string? v, string? want) => Assert.Equal(want, NetcodeFingerprint.IgnoringExactMath(v));

    // ---------------- 1v1 ----------------

    [Theory]
    [InlineData(Pre5)]     // pre.5
    [InlineData(null)]     // pre.3/pre.4
    [InlineData(Pre6)]     // pre.6
    [InlineData(On)]       // pre.7 ExactMath on
    [InlineData(Off)]      // pre.7 ExactMath off
    public void OneOnOne_Pre5MatchesEveryVersion(string? other)
    {
        Assert.True(OneOnOnePairs(Pre5, other, out var mm));
        Assert.Equal(0, mm.NetcodeBlocks);
        Assert.True(OneOnOnePairs(other, Pre5, out var mm2));
        Assert.Equal(0, mm2.NetcodeBlocks);
    }

    [Fact]
    public void OneOnOne_EditedProfileStillNeedsAnExactMatch()
    {
        Assert.False(OneOnOnePairs(Pre5, Edited, out var mm));
        Assert.True(mm.NetcodeBlocks > 0);
        Assert.False(OneOnOnePairs(Edited, Pre5, out _));
    }

    // ---------------- Mix Match ----------------

    [Theory]
    [InlineData(null)]
    [InlineData(Pre5)]
    [InlineData(Pre6)]
    [InlineData(On)]
    [InlineData(Off)]
    public void MixMatch_Pre5WithThreeOfAnyVersion(string? other)
    {
        var mm = New(P((1, Pre5), (2, other), (3, other), (4, other)));
        var es = new[] { Entry(Mix, 1), Entry(Mix, 2), Entry(Mix, 3), Entry(Mix, 4) };
        for (var i = 0; i < es.Length; i++) mm.Entry(es[i], 0);
        var r = mm.Check(es[0].Myclient.NodeId, 1).Room;
        Assert.NotNull(r);
        Assert.Equal(4, r!.Humans);
        Assert.Equal(0, mm.NetcodeBlocks);
    }

    [Fact]
    public void MixMatch_AllVersionsInOneRoom()
    {
        var mm = New(P((1, Pre5), (2, On), (3, Pre6)));    // 4 = pre.4 (none); pre.7 off joins if anyone leaves
        var es = new[] { Entry(Mix, 1), Entry(Mix, 2), Entry(Mix, 3), Entry(Mix, 4) };
        for (var i = 0; i < es.Length; i++) mm.Entry(es[i], 0);
        var r = mm.Check(es[0].Myclient.NodeId, 1).Room;
        Assert.NotNull(r);
        Assert.Equal(4, r!.Humans);
    }

    [Fact]
    public void MixMatch_StillNeedsFourHumans()
    {
        var mm = New(P((1, Pre5), (2, On), (3, Pre6)));
        var es = new[] { Entry(Mix, 1), Entry(Mix, 2), Entry(Mix, 3) };
        for (var i = 0; i < es.Length; i++) mm.Entry(es[i], 0);
        for (var t = 1; t < 30; t += 3) Assert.Null(mm.Check(es[0].Myclient.NodeId, t).Room);
    }

    [Fact]
    public void MixMatch_Pre5TeamPlusSolos()
    {
        var mm = New(P((1, Pre5), (2, On), (3, Pre6)));       // duo pre.5 + pre.7 on, solo pre.6, solo pre.4
        var duo = Entry(Mix, 1, 2); var s3 = Entry(Mix, 3); var s4 = Entry(Mix, 4);
        mm.Entry(duo, 0); mm.Entry(s3, 0); mm.Entry(s4, 0);
        var r = mm.Check(duo.Myclient.NodeId, 1).Room;
        Assert.NotNull(r);
        Assert.Equal(4, r!.Humans);
    }

    // ---------------- class teams / solos ----------------

    [Theory]
    [InlineData(null)]
    [InlineData(Pre5)]
    [InlineData(Pre6)]
    [InlineData(On)]
    [InlineData(Off)]
    public void ClassTeams_Pre5TeamVsEveryVersion(string? other)
    {
        var mm = New(P((1, Pre5), (2, Pre5), (3, other), (4, other)));
        var t1 = Entry(ClassTeam, 1, 2, attr2: 2); var t2 = Entry(ClassTeam, 3, 4, attr2: 2);
        mm.Entry(t1, 0); mm.Entry(t2, 0);
        var r = mm.Check(t1.Myclient.NodeId, 1).Room;
        Assert.NotNull(r);
        Assert.Equal(4, r!.Humans);
        Assert.Equal(0, mm.NetcodeBlocks);
    }

    [Fact]
    public void ClassTeams_Pre5TeamWithEditedTeamStillApart()
    {
        var mm = New(P((1, Pre5), (2, Pre5), (3, Edited), (4, Edited)));
        var t1 = Entry(ClassTeam, 1, 2, attr2: 2); var t2 = Entry(ClassTeam, 3, 4, attr2: 2);
        mm.Entry(t1, 0); mm.Entry(t2, 0);
        for (var t = 1; t < 20; t += 3) Assert.Null(mm.Check(t1.Myclient.NodeId, t).Room);
        Assert.True(mm.NetcodeBlocks > 0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Pre5)]
    [InlineData(Pre6)]
    [InlineData(On)]
    [InlineData(Off)]
    public void ClassSolos_Pre5WithThreeOfAnyVersion(string? other)
    {
        var mm = New(P((1, Pre5), (2, other), (3, other), (4, other)));
        var es = new[] { Entry(ClassSolo, 1, attr2: 2), Entry(ClassSolo, 2, attr2: 2), Entry(ClassSolo, 3, attr2: 2), Entry(ClassSolo, 4, attr2: 2) };
        for (var i = 0; i < es.Length; i++) mm.Entry(es[i], 0);
        var r = mm.Check(es[0].Myclient.NodeId, 1).Room;
        Assert.NotNull(r);
        Assert.Equal(4, r!.Humans);
        Assert.Equal(0, mm.NetcodeBlocks);
    }

    [Fact]
    public void ClassSolos_AllVersionsInOneRoom()
    {
        var mm = New(P((1, Pre5), (2, Off), (3, Pre6)));
        var es = new[] { Entry(ClassSolo, 1, attr2: 2), Entry(ClassSolo, 2, attr2: 2), Entry(ClassSolo, 3, attr2: 2), Entry(ClassSolo, 4, attr2: 2) };
        for (var i = 0; i < es.Length; i++) mm.Entry(es[i], 0);
        var r = mm.Check(es[0].Myclient.NodeId, 1).Room;
        Assert.NotNull(r);
        Assert.Equal(4, r!.Humans);
    }
}
