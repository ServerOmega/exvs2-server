using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-06] Netcode settings fingerprint: two different non-empty values never share a match; a missing (or
// malformed) value is compatible with everyone, so older Clients are never locked out. Fake entries only.
public class NetcodeFingerprintMatchTests
{
    private const string A = "n1-5a5a5a5a5a5a5a5a";   // [2026-12-07] was n1-aaf61b1ad1ca268f, which is pre.5's shared profile and now compares as pre.6's
    private const string B = "n1-0123456789abcdef";
    private const uint OneOnOne = 20, Mix = 23, ClassSolo = 13;

    private uint _node = 9100;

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

    // ---------------- format ----------------

    [Theory]
    [InlineData("n1-aaf61b1ad1ca268f", true)]
    [InlineData("n1-AAF61B1AD1CA268F", false)]       // upper case is not what a Client sends
    [InlineData("n1-aaf61b1ad1ca268", false)]        // 15 digits
    [InlineData("n1-aaf61b1ad1ca268f0", false)]      // 17 digits
    [InlineData("n2-aaf61b1ad1ca268f", false)]
    [InlineData(" n1-aaf61b1ad1ca268f", false)]
    [InlineData("n1-aaf61b1ad1ca268g", false)]
    [InlineData("n1-aaf61b1ad1ca268f,n1-0123456789abcdef", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyTheExactFormatCounts(string? v, bool ok) => Assert.Equal(ok ? v : null, NetcodeFingerprint.Clean(v));

    // ---------------- matchmaker ----------------

    [Fact]
    public void SameFingerprintsMatch()
    {
        var mm = New(new() { [1] = A, [2] = A });
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 2);
        mm.Entry(a, 0); mm.Entry(b, 1);
        Assert.NotNull(mm.Check(a.Myclient.NodeId, 2).Room);
        Assert.Equal(0, mm.NetcodeBlocks);
    }

    [Fact]
    public void DifferentFingerprintsAreKeptApartAndLoggedOnce()
    {
        var log = new List<string>();
        var mm = New(new() { [1] = A, [2] = B }, log);
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 2);
        mm.Entry(a, 0); mm.Entry(b, 1);
        for (var t = 2; t < 30; t += 3) { Assert.Null(mm.Check(a.Myclient.NodeId, t).Room); Assert.Null(mm.Check(b.Myclient.NodeId, t).Room); }
        Assert.True(mm.NetcodeBlocks > 0);
        var lines = log.Where(l => l.StartsWith("netcode-profile:")).ToList();
        Assert.Single(lines);
        Assert.Contains(A, lines[0]); Assert.Contains(B, lines[0]); Assert.Contains("kept apart", lines[0]);
        Assert.DoesNotContain("203.0.113.1", lines[0]);
        Assert.DoesNotContain(" am=", lines[0]);
    }

    [Fact]
    public void MissingMatchesAnything()
    {
        var mm = New(new() { [1] = A });              // 2 is an older Client: no fingerprint
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 2);
        mm.Entry(a, 0); mm.Entry(b, 1);
        Assert.NotNull(mm.Check(a.Myclient.NodeId, 2).Room);

        var mm2 = New(new());                          // nobody reports one (today's Clients): unchanged behavior
        var c = Entry(OneOnOne, 3); var d = Entry(OneOnOne, 4);
        mm2.Entry(c, 0); mm2.Entry(d, 1);
        Assert.NotNull(mm2.Check(c.Myclient.NodeId, 2).Room);
        Assert.Equal(0, mm2.NetcodeBlocks);
    }

    [Fact]
    public void MalformedCountsAsMissing()
    {
        var mm = New(new() { [1] = A, [2] = "n1-NOT-A-REAL-VALUE" });
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 2);
        mm.Entry(a, 0); mm.Entry(b, 1);
        Assert.NotNull(mm.Check(a.Myclient.NodeId, 2).Room);
        Assert.Equal(0, mm.NetcodeBlocks);
    }

    [Fact]
    public void FourPlayersSplitByFingerprint()
    {
        var mm = New(new() { [1] = A, [2] = B, [3] = B, [4] = A });
        var es = new[] { Entry(OneOnOne, 1), Entry(OneOnOne, 2), Entry(OneOnOne, 3), Entry(OneOnOne, 4) };
        for (var i = 0; i < es.Length; i++) mm.Entry(es[i], i);
        var r1 = mm.Check(es[0].Myclient.NodeId, 5).Room!;
        var r2 = mm.Check(es[1].Myclient.NodeId, 5).Room!;
        Assert.Equal(new[] { es[0].Myclient.NodeId, es[3].Myclient.NodeId }.OrderBy(x => x), r1.Clients.Select(c => c.Client.NodeId).OrderBy(x => x));
        Assert.Equal(new[] { es[1].Myclient.NodeId, es[2].Myclient.NodeId }.OrderBy(x => x), r2.Clients.Select(c => c.Client.NodeId).OrderBy(x => x));
    }

    [Fact]
    public void MixTeamCountsBothMembers()
    {
        // Mix: a paired team (members 1 and 2) plus two solos. The team's second member runs other settings: no room.
        var mm = New(new() { [1] = A, [2] = B, [3] = A, [4] = A });
        var duo = Entry(Mix, 1, 2); var s3 = Entry(Mix, 3); var s4 = Entry(Mix, 4);
        mm.Entry(duo, 0); mm.Entry(s3, 0); mm.Entry(s4, 0);
        for (var t = 1; t < 20; t += 3) Assert.Null(mm.Check(duo.Myclient.NodeId, t).Room);
        Assert.True(mm.NetcodeBlocks > 0);

        // Same shape, the team agrees and one solo is an older Client: the 4-human room forms.
        var mm2 = New(new() { [1] = A, [2] = A, [3] = A });
        var duo2 = Entry(Mix, 1, 2); var t3 = Entry(Mix, 3); var t4 = Entry(Mix, 4);
        mm2.Entry(duo2, 0); mm2.Entry(t3, 0); mm2.Entry(t4, 0);
        var r = mm2.Check(duo2.Myclient.NodeId, 1).Room;
        Assert.NotNull(r);
        Assert.Equal(4, r!.Humans);                    // Mix still needs 4 humans; no CPU fill
    }

    [Fact]
    public void ClassMatchSolosNeverMixSettings()
    {
        var mm = New(new() { [1] = A, [2] = A, [3] = A, [4] = B });
        var es = new[] { Entry(ClassSolo, 1, attr2: 2), Entry(ClassSolo, 2, attr2: 2), Entry(ClassSolo, 3, attr2: 2), Entry(ClassSolo, 4, attr2: 2) };
        for (var i = 0; i < es.Length; i++) mm.Entry(es[i], 0);
        for (var t = 1; t < 20; t += 3) Assert.Null(mm.Check(es[0].Myclient.NodeId, t).Room);

        var mm2 = New(new() { [1] = A, [2] = A, [3] = A, [4] = A });
        var fs = new[] { Entry(ClassSolo, 1, attr2: 2), Entry(ClassSolo, 2, attr2: 2), Entry(ClassSolo, 3, attr2: 2), Entry(ClassSolo, 4, attr2: 2) };
        for (var i = 0; i < fs.Length; i++) mm2.Entry(fs[i], 0);
        var r = mm2.Check(fs[0].Myclient.NodeId, 1).Room;
        Assert.NotNull(r);
        Assert.Equal(4, r!.Humans);
    }

    // ---------------- presence ----------------

    [Fact]
    public void PresenceStoresTheValueAndOmittedOrMalformedClearsIt()
    {
        var p = new PlayerPresenceStore();
        p.Upsert(new PresenceReport { PilotId = 9, NetcodeProfile = A }, 0);
        Assert.Equal(A, p.NetcodeOf(9, 1, 90));
        p.Upsert(new PresenceReport { PilotId = 9, NetcodeProfile = "junk" }, 2);
        Assert.Null(p.NetcodeOf(9, 3, 90));
        p.Upsert(new PresenceReport { PilotId = 9, NetcodeProfile = B }, 4);
        Assert.Equal(B, p.NetcodeOf(9, 5, 90));
        Assert.Null(p.NetcodeOf(9, 200, 90));          // stale presence = missing
        p.Upsert(new PresenceReport { PilotId = 9 }, 300);   // older Client
        Assert.Null(p.NetcodeOf(9, 301, 90));
    }
}
