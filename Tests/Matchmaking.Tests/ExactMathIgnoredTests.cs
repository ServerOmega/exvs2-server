using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-07 ExactMath] The matchmaker ignores the ExactMath switch in the netcode fingerprint: Client 0.1.0-pre.3/pre.4 (no
// fingerprint), pre.6 (fingerprint without ExactMath) and pre.7 (ExactMath on or off) can all be matched together. Other
// settings still have to agree exactly as before. Fake entries only.
public class ExactMathIgnoredTests
{
    private const string On = NetcodeFingerprint.Pre7SharedExactMathOn;
    private const string Off = NetcodeFingerprint.Pre7SharedExactMathOff;
    private const string Pre6 = NetcodeFingerprint.Pre6Shared;
    private const string Pre5Like = "n1-5555555555555555";    // a made-up value standing for any other settings (not pre.5's real profile)
    private const string Edited = "n1-0123456789abcdef";
    private const uint OneOnOne = 20, Mix = 23, ClassSolo = 13, ClassTeam = 14;

    private uint _node = 9500;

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

    private static Matchmaker New(Dictionary<uint, string?> prints, List<string>? log = null) =>
        new(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, NoCpuPartner = true, Log = log == null ? null : log.Add,
            NetcodeProfileOf = am => prints.TryGetValue(am, out var v) ? v : null,
        };

    private bool Pairs(string? a, string? b, out Matchmaker mm)
    {
        var prints = new Dictionary<uint, string?>();
        if (a != null) prints[1] = a;
        if (b != null) prints[2] = b;
        mm = New(prints);
        var ea = Entry(OneOnOne, 1); var eb = Entry(OneOnOne, 2);
        mm.Entry(ea, 0); mm.Entry(eb, 1);
        for (var t = 2; t < 30; t += 3)
            if (mm.Check(ea.Myclient.NodeId, t).Room != null) return true;
        return false;
    }

    [Theory]
    [InlineData(On, Pre6)]
    [InlineData(On, Off)]
    [InlineData(On, On)]
    [InlineData(Off, Pre6)]
    [InlineData(Off, Off)]
    [InlineData(Pre6, Pre6)]
    [InlineData(On, null)]       // pre.3/pre.4: no fingerprint
    [InlineData(Off, null)]
    [InlineData(Pre6, null)]
    [InlineData(null, null)]
    [InlineData(Pre5Like, null)]
    [InlineData(Edited, null)]
    [InlineData(Edited, Edited)]
    public void OneOnOne_Matches(string? a, string? b)
    {
        Assert.True(Pairs(a, b, out var mm));
        Assert.Equal(0, mm.NetcodeBlocks);
        Assert.True(Pairs(b, a, out var mm2));    // both orders
        Assert.Equal(0, mm2.NetcodeBlocks);
    }

    [Theory]
    [InlineData(On, Pre5Like)]   // other delay settings still have to agree
    [InlineData(Off, Pre5Like)]
    [InlineData(Pre6, Pre5Like)]
    [InlineData(On, Edited)]
    [InlineData(Pre6, Edited)]
    public void OneOnOne_OtherSettingsStillKeptApart(string a, string b)
    {
        Assert.False(Pairs(a, b, out var mm));
        Assert.True(mm.NetcodeBlocks > 0);
        Assert.False(Pairs(b, a, out _));
    }

    [Theory]
    [InlineData(On, Pre6)]
    [InlineData(Off, Pre6)]
    [InlineData(Pre6, Pre6)]
    [InlineData(Edited, Edited)]
    [InlineData(null, null)]
    public void IgnoringExactMath_MapsOnlyTheKnownSharedValues(string? v, string? want) => Assert.Equal(want, NetcodeFingerprint.IgnoringExactMath(v));

    [Fact]
    public void MixMatch_AllFourKindsTogether()
    {
        // pre.7 on, pre.7 off, pre.6, pre.4 (none): one 4-human room
        var mm = New(new() { [1] = On, [2] = Off, [3] = Pre6 });
        var es = new[] { Entry(Mix, 1), Entry(Mix, 2), Entry(Mix, 3), Entry(Mix, 4) };
        for (var i = 0; i < es.Length; i++) mm.Entry(es[i], 0);
        var r = mm.Check(es[0].Myclient.NodeId, 1).Room;
        Assert.NotNull(r);
        Assert.Equal(4, r!.Humans);
        Assert.Equal(0, mm.NetcodeBlocks);
    }

    [Fact]
    public void MixMatch_StillNeedsFourHumans()
    {
        var mm = New(new() { [1] = On, [2] = Pre6, [3] = Off });
        var es = new[] { Entry(Mix, 1), Entry(Mix, 2), Entry(Mix, 3) };
        for (var i = 0; i < es.Length; i++) mm.Entry(es[i], 0);
        for (var t = 1; t < 30; t += 3) Assert.Null(mm.Check(es[0].Myclient.NodeId, t).Room);
    }

    [Fact]
    public void MixMatch_TeamAndSolosAcrossVersions()
    {
        var mm = New(new() { [1] = On, [2] = Pre6, [3] = Off });       // duo pre.7 on + pre.6, solo pre.7 off, solo pre.4
        var duo = Entry(Mix, 1, 2); var s3 = Entry(Mix, 3); var s4 = Entry(Mix, 4);
        mm.Entry(duo, 0); mm.Entry(s3, 0); mm.Entry(s4, 0);
        var r = mm.Check(duo.Myclient.NodeId, 1).Room;
        Assert.NotNull(r);
        Assert.Equal(4, r!.Humans);

        var mm2 = New(new() { [1] = On, [2] = Pre5Like, [3] = Off });  // a teammate with other delay settings: no room
        var duo2 = Entry(Mix, 1, 2); var t3 = Entry(Mix, 3); var t4 = Entry(Mix, 4);
        mm2.Entry(duo2, 0); mm2.Entry(t3, 0); mm2.Entry(t4, 0);
        for (var t = 1; t < 20; t += 3) Assert.Null(mm2.Check(duo2.Myclient.NodeId, t).Room);
        Assert.True(mm2.NetcodeBlocks > 0);
    }

    [Fact]
    public void ClassTeams_OnVsPre6AndPre4()
    {
        var mm = New(new() { [1] = On, [2] = On, [3] = Pre6 });          // team 3+4: pre.6 and pre.4
        var t1 = Entry(ClassTeam, 1, 2, attr2: 2); var t2 = Entry(ClassTeam, 3, 4, attr2: 2);
        mm.Entry(t1, 0); mm.Entry(t2, 0);
        var r = mm.Check(t1.Myclient.NodeId, 1).Room;
        Assert.NotNull(r);
        Assert.Equal(4, r!.Humans);
        Assert.Equal(0, mm.NetcodeBlocks);
    }

    [Fact]
    public void ClassSolos_AllKinds()
    {
        var mm = New(new() { [1] = On, [2] = Off, [3] = Pre6 });
        var es = new[] { Entry(ClassSolo, 1, attr2: 2), Entry(ClassSolo, 2, attr2: 2), Entry(ClassSolo, 3, attr2: 2), Entry(ClassSolo, 4, attr2: 2) };
        for (var i = 0; i < es.Length; i++) mm.Entry(es[i], 0);
        var r = mm.Check(es[0].Myclient.NodeId, 1).Room;
        Assert.NotNull(r);
        Assert.Equal(4, r!.Humans);
    }

    [Fact]
    public void ClassSolos_OtherSettingsStillKeptApart()
    {
        var mm = New(new() { [1] = On, [2] = Off, [3] = Pre6, [4] = Pre5Like });
        var es = new[] { Entry(ClassSolo, 1, attr2: 2), Entry(ClassSolo, 2, attr2: 2), Entry(ClassSolo, 3, attr2: 2), Entry(ClassSolo, 4, attr2: 2) };
        for (var i = 0; i < es.Length; i++) mm.Entry(es[i], 0);
        for (var t = 1; t < 20; t += 3) Assert.Null(mm.Check(es[0].Myclient.NodeId, t).Room);
    }
}
