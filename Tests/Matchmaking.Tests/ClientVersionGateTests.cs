using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-13 min client version] NetcodeCheck.MinClientVersion: reading and comparing the Client version a player reports,
// the verdict, and local entry / search enforcement. Fake entries only.
public class ClientVersionGateTests
{
    private const string Key = "aabbccddeeff00112233445566778899aabbccddeeff00112233445566778899";

    // ---------------- parsing and ordering ----------------

    [Theory]
    [InlineData("exvs2-client/0.1.0-pre.11", "0.1.0-pre.12", true)]        // the case that matters: pre.11 is below pre.12
    [InlineData("exvs2-client/0.1.0-pre.12", "0.1.0-pre.12", false)]       // equal is allowed
    [InlineData("exvs2-client/0.1.0-pre.13", "0.1.0-pre.12", false)]
    [InlineData("exvs2-client/0.1.0-pre.9", "0.1.0-pre.12", true)]         // numeric, not text (9 < 12)
    [InlineData("exvs2-client/0.1.0-pre.100", "0.1.0-pre.12", false)]
    [InlineData("exvs2-client/0.1.0", "0.1.0-pre.12", false)]              // a final release is newer than its pre-releases
    [InlineData("exvs2-client/0.1.1-pre.1", "0.1.0-pre.12", false)]
    [InlineData("exvs2-client/0.2.0-pre.1", "0.1.0-pre.12", false)]
    [InlineData("exvs2-client/1.0.0-pre.1", "0.1.0-pre.12", false)]
    [InlineData("exvs2-client/0.0.9", "0.1.0-pre.12", true)]
    [InlineData("exvs2-client/0.1.0-pre.12", "0.1.0", true)]               // a pre-release is below its final release
    [InlineData("exvs2-client/0.1.0-pre.11+abc123", "0.1.0-pre.12", true)] // +build metadata is ignored
    [InlineData("exvs2-client/0.1.0-pre.12+abc123", "0.1.0-pre.12", false)]
    [InlineData("exvs2-client/0.1.0-pre.12+abc123", "0.1.0-pre.12+zzz", false)]
    [InlineData("0.1.0-pre.11", "0.1.0-pre.12", true)]                     // no product prefix
    [InlineData("v0.1.0-pre.11", "0.1.0-pre.12", true)]
    [InlineData("EXVS2-Client/0.1.0-pre.11", "0.1.0-pre.12", true)]        // product compared without case
    [InlineData("exvs2-client/0.1.0-pre.11", " 0.1.0-pre.12 ", true)]      // setting is trimmed
    // test builds: plain semver would rank "11-test" above 12; here a pre.11 test build stays below pre.12
    [InlineData("exvs2-client/0.1.0-pre.11-test.554a988", "0.1.0-pre.12", true)]
    [InlineData("exvs2-client/0.1.0-pre.11-telemetry.local.1+03a2", "0.1.0-pre.12", true)]
    [InlineData("exvs2-client/0.1.0-pre.12-test.abc", "0.1.0-pre.12", false)]   // a pre.12 test build is at least pre.12
    [InlineData("exvs2-client/0.1.0-pre.12-test.abc", "0.1.0-pre.13", true)]
    [InlineData("exvs2-client/0.1.0-alpha.3", "0.1.0-pre.12", true)]       // text sorts by name: alpha < pre
    [InlineData("exvs2-client/0.1.0-rc.1", "0.1.0-pre.12", false)]
    public void IsBelow_ComparesLikeSemverWithNumericPreReleases(string reported, string min, bool below) =>
        Assert.Equal(below, ClientVersionGate.IsBelow(reported, min));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_MinimumIsOff_SoEveryoneIsAllowed(string? min)
    {
        Assert.False(ClientVersionGate.IsBelow("exvs2-client/0.0.1", min));
        Assert.False(ClientVersionGate.IsBelow("exvs2-client/0.1.0-pre.1", min));
        Assert.True(ClientVersionGate.IsValidMinimum(min));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("exvs2-client/")]
    [InlineData("exvs2-client/garbage")]
    [InlineData("exvs2-client/1.2")]
    [InlineData("exvs2-client/1.2.3.4")]
    [InlineData("exvs2-client/a.b.c")]
    [InlineData("exvs2-client/1.2.3-")]
    [InlineData("exvs2-client/1.2.3-pre..1")]
    [InlineData("server-infinite/0.7.0+34ff79a")]                           // another product (a card server's own presence) is never judged
    [InlineData("someone-else/0.0.1")]
    public void MissingUnreadableOrForeignReportedVersions_NeverBlock(string? reported) =>
        Assert.False(ClientVersionGate.IsBelow(reported, "0.1.0-pre.12"));

    [Theory]
    [InlineData("garbage")]
    [InlineData("1.2")]
    [InlineData("exvs2-client/0.1.0-pre.12x y")]
    public void UnreadableMinimum_CountsAsOff_AndIsReported(string min)
    {
        Assert.False(ClientVersionGate.IsValidMinimum(min));
        Assert.False(ClientVersionGate.IsBelow("exvs2-client/0.0.1", min));
    }

    [Theory]
    [InlineData("0.1.0-pre.12")]
    [InlineData("0.1.0")]
    [InlineData("v1.2.3+build")]
    [InlineData("exvs2-client/0.1.0-pre.12")]
    public void ReadableMinimums_AreValid(string min) => Assert.True(ClientVersionGate.IsValidMinimum(min));

    [Fact]
    public void Parse_ReadsParts_AndSaysWhenTheProductIsForeign()
    {
        var p = ClientVersionGate.Parse("exvs2-client/0.1.0-pre.12+abc", out var foreign)!;
        Assert.False(foreign);
        Assert.Equal((0L, 1L, 0L), (p.Major, p.Minor, p.Patch));
        Assert.Equal(new[] { "pre", "12" }, p.Pre);
        Assert.Null(ClientVersionGate.Parse("server-infinite/0.7.0", out foreign));
        Assert.True(foreign);
        Assert.Empty(ClientVersionGate.Parse("1.2.3")!.Pre);
    }

    [Fact]
    public void Compare_IsAntisymmetric_OnASortedList()
    {
        var sorted = new[] { "0.0.9", "0.1.0-alpha.1", "0.1.0-pre.2", "0.1.0-pre.9", "0.1.0-pre.11", "0.1.0-pre.11-test.1", "0.1.0-pre.12", "0.1.0-pre.12.1", "0.1.0-pre.100", "0.1.0", "0.1.1-pre.1", "0.2.0", "1.0.0" }
            .Select(s => ClientVersionGate.Parse(s)!).ToArray();
        for (var i = 0; i < sorted.Length; i++)
            for (var j = 0; j < sorted.Length; j++)
                Assert.Equal(Math.Sign(i.CompareTo(j)), Math.Sign(ClientVersionGate.Compare(sorted[i], sorted[j])));
    }

    // ---------------- the verdict ----------------

    [Fact]
    public void Verdict_RefusesABelowMinimumClient_WithItsOwnCodeAndOnePlainLine()
    {
        var s = new NetcodeStatus(Key, true, true, true, true, "exvs2-client/0.1.0-pre.11");
        Assert.Equal(NetcodeRefusal.ClientOutdated, NetcodeGate.Verdict(s, false, false, "0.1.0-pre.12"));
        Assert.Equal(NetcodeRefusal.None, NetcodeGate.Verdict(s, false, false, null));
        Assert.Equal(NetcodeRefusal.None, NetcodeGate.Verdict(s, false, false, ""));
        Assert.Equal(NetcodeRefusal.None, NetcodeGate.Verdict(s with { ClientVersion = "exvs2-client/0.1.0-pre.12" }, false, false, "0.1.0-pre.12"));
        Assert.Equal(NetcodeRefusal.None, NetcodeGate.Verdict(s with { ClientVersion = null }, false, false, "0.1.0-pre.12"));   // unknown version never blocks
        Assert.Equal(NetcodeRefusal.None, NetcodeGate.Verdict(null, false, false, "0.1.0-pre.12"));
        Assert.Equal("client_outdated", NetcodeGate.Code(NetcodeRefusal.ClientOutdated));
        var m = NetcodeGate.Message(NetcodeRefusal.ClientOutdated);
        Assert.Contains("Update", m);
        Assert.Contains("Client", m);
        Assert.DoesNotContain("\n", m);
        Assert.DoesNotContain("pre.1", m);   // no version numbers or addresses in the player's line
    }

    [Fact]
    public void Verdict_ModifiedExeStillWinsOverOutdated_AndOutdatedWinsOverTheFileChecks()
    {
        var old = "exvs2-client/0.1.0-pre.11";
        Assert.Equal(NetcodeRefusal.ExeNotOriginal, NetcodeGate.Verdict(new NetcodeStatus(Key, false, true, true, true, old), false, false, "0.1.0-pre.12"));
        Assert.Equal(NetcodeRefusal.ClientOutdated, NetcodeGate.Verdict(new NetcodeStatus(Key, true, false, false, true, old), false, false, "0.1.0-pre.12"));
    }

    // ---------------- local entry and search ----------------

    private uint _node = 9700;

    private static Client Cl(uint node)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"P{node}", LocId = $"L{node}", PrefCode = 13,
            GlobalIpaddress = "203.0.113.7", NatMappingType = NatMappingType.NmEndpointIndependent,
            NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private Request.EntryMatching Entry(uint am, uint? partnerAm = null)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(++_node), MatchingTimeout = 600,
            Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = 20 }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        if (partnerAm is uint p)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(++_node), Player = new Player { BanapassportAmId = p } });
        return e;
    }

    private static Matchmaker New(Dictionary<uint, string?> versions, string min, List<string>? log = null) =>
        new(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, NoCpuPartner = true, Log = log == null ? null : log.Add,
            MinClientVersion = min,
            NetcodeStatusOf = am => versions.TryGetValue(am, out var v) ? new NetcodeStatus(Key, true, true, true, true, v) : null,
        };

    [Fact]
    public void BelowMinimum_IsRefusedAtEntry_AndNeverQueues()
    {
        var log = new List<string>();
        var mm = New(new() { [1] = "exvs2-client/0.1.0-pre.11" }, "0.1.0-pre.12", log);
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(Entry(1), 0));
        Assert.Equal(0, mm.QueueLength);
        Assert.Equal(1, mm.NetcodeGateRefusals);
        Assert.Contains(log, l => l.StartsWith("netcode-check:") && l.Contains("client_outdated"));
        Assert.DoesNotContain(log, l => l.Contains("pre.11"));    // the line names the cab and reason only
    }

    [Theory]
    [InlineData("exvs2-client/0.1.0-pre.12")]
    [InlineData("exvs2-client/0.1.0-pre.12+abc")]
    [InlineData("exvs2-client/0.1.0-pre.13")]
    [InlineData("exvs2-client/0.1.0")]
    [InlineData(null)]                                                     // version not known: never blocks
    public void AtOrAboveMinimum_Queues(string? version)
    {
        var mm = New(new() { [1] = version }, "0.1.0-pre.12");
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(1), 0));
        Assert.Equal(1, mm.QueueLength);
    }

    [Fact]
    public void Disabled_AllowsEveryVersion()
    {
        var mm = New(new() { [1] = "exvs2-client/0.0.1", [2] = "exvs2-client/0.1.0-pre.1" }, "");
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(1), 0));
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(2), 0));
        var junk = New(new() { [1] = "exvs2-client/0.0.1" }, "not a version");     // an unreadable setting is off, not "refuse everyone"
        Assert.Equal(ErrorCode.Success, junk.Entry(Entry(1), 0));
    }

    [Fact]
    public void Pre11_AndPre12_NeverShareARoom_WhenTheMinimumIsPre12()
    {
        var mm = New(new() { [1] = "exvs2-client/0.1.0-pre.11", [2] = "exvs2-client/0.1.0-pre.12", [3] = "exvs2-client/0.1.0-pre.12" }, "0.1.0-pre.12");
        var old = Entry(1); var a = Entry(2); var b = Entry(3);
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(old, 0));
        Assert.Equal(ErrorCode.Success, mm.Entry(a, 0));
        Assert.Equal(ErrorCode.Success, mm.Entry(b, 1));
        Assert.NotNull(mm.Check(a.Myclient.NodeId, 2).Room);
    }

    [Fact]
    public void ASearchInProgress_StopsWhenPresenceShowsAnOldClient()
    {
        var versions = new Dictionary<uint, string?> { [1] = "exvs2-client/0.1.0-pre.12" };
        var log = new List<string>();
        var mm = New(versions, "0.1.0-pre.12", log);
        var a = Entry(1);
        Assert.Equal(ErrorCode.Success, mm.Entry(a, 0));
        versions[1] = "exvs2-client/0.1.0-pre.11";
        var r = mm.Check(a.Myclient.NodeId, 1);
        Assert.Equal(ErrorCode.MatchCanceled, r.Code);
        Assert.Null(r.Room);
        Assert.Contains(log, l => l.StartsWith("netcode-check:") && l.Contains("search stopped") && l.Contains("client_outdated"));
    }

    [Fact]
    public void ARefusedTeamMember_RefusesTheWholeTeam()
    {
        var mm = New(new() { [1] = "exvs2-client/0.1.0-pre.12", [2] = "exvs2-client/0.1.0-pre.11" }, "0.1.0-pre.12");
        Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(Entry(1, 2), 0));
        Assert.Equal(0, mm.QueueLength);
    }
}
