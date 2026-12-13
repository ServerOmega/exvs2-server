using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-13] Federated search tickets carry each player's netcode settings fingerprint and Client version ("nets" / "cvs"), so a
// server compares a peer's players like its own: different delay settings never share a room, and NetcodeCheck.MinClientVersion keeps old
// Clients out of cross-server rooms too. A peer that predates the fields sends none, and then nothing changes (unless RequireRemoteNetcode).
public class FederationNetcodeTests
{
    private const uint OneOnOne = 20;
    private const string Pre12 = "n1-edacb8144e32f16e";          // 0.1.0-pre.12's shared profile
    private const string P11 = "exvs2-client/0.1.0-pre.11", P12 = "exvs2-client/0.1.0-pre.12";

    private static PlayerConn Wired() => new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 };

    /// <summary>What one server knows about its own players' presence.</summary>
    private sealed class Seen
    {
        public readonly Dictionary<uint, string> Nets = new();
        public readonly Dictionary<uint, string> Versions = new();
    }

    /// <summary>A server. <paramref name="sendsFields"/> false = a peer that predates the fields: no lookups, nothing exported.</summary>
    private static Action<Matchmaker> Tweak(Seen s, bool sendsFields = true, string min = "", bool requireRemote = false) => m =>
    {
        if (sendsFields)
        {
            m.NetcodeProfileOf = am => s.Nets.GetValueOrDefault(am);
            m.NetcodeStatusOf = am => s.Versions.TryGetValue(am, out var v) ? new NetcodeStatus(null, null, null, null, null, v) : null;
        }
        m.MinClientVersion = min;
        m.RequireRemoteNetcode = requireRemote;
    };

    /// <summary>Only the hosting server's rules apply to a cross-server room, and which side hosts depends on server ids
    /// and on who has heard whom yet, so the tests pin it.</summary>
    private static void MakeHost(FedServer host, FedServer other)
    {
        host.Mm.FedMayHostWith = _ => true;
        other.Mm.FedMayHostWith = _ => false;
    }

    private static (FedWorld W, FedServer La, FedServer Fr, Seen LaSeen, Seen FrSeen) Two(bool laSends = true, bool frSends = true,
        string laMin = "", string frMin = "", bool laRequires = false, bool laHosts = true)
    {
        var la = new Seen(); var fr = new Seen();
        var w = new FedWorld();
        var a = w.Add("la", 101, mmTweak: Tweak(la, laSends, laMin, laRequires));
        var b = w.Add("fr", 202, mmTweak: Tweak(fr, frSends, frMin));
        w.Start();
        if (laHosts) MakeHost(a, b); else MakeHost(b, a);
        return (w, a, b, la, fr);
    }

    private static async Task<(bool Paired, FedServer La, FedServer Fr)> Try(FedWorld w, FedServer la, FedServer fr, Action<uint, uint> setup)
    {
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        setup(a.Am, b.Am);
        await w.Pump(4);
        var ra = w.Room(la, a.Node); var rb = w.Room(fr, b.Node);
        Assert.Equal(ra != null, rb != null);          // never a half room
        return (ra != null, la, fr);
    }

    // ---------------- fingerprints cross servers ----------------

    [Fact]
    public async Task SameFingerprint_OnTwoServers_StillPairs()
    {
        var (w, la, fr, ls, fs) = Two();
        var (paired, _, _) = await Try(w, la, fr, (a, b) => { ls.Nets[a] = Pre12; fs.Nets[b] = Pre12; });
        Assert.True(paired);
        Assert.Equal(0, la.Mm.NetcodeBlocks + fr.Mm.NetcodeBlocks);
    }

    [Fact]
    public async Task DifferentFingerprints_OnTwoServers_AreKeptApart()
    {
        var (w, la, fr, ls, fs) = Two();
        var (paired, _, _) = await Try(w, la, fr, (a, b) => { ls.Nets[a] = Pre12; fs.Nets[b] = NetcodeFingerprint.Pre7SharedExactMathOn; });
        Assert.False(paired);
        Assert.True(la.Mm.NetcodeBlocks + fr.Mm.NetcodeBlocks > 0);
        lock (la.Log) Assert.Contains(la.Log, l => l.StartsWith("netcode-profile:") && l.Contains("kept apart"));
    }

    [Fact]
    public async Task TheSwitchIsSeenFromBothSides_NotOnlyTheHost()
    {
        // whichever server hosts the room, the check runs: try both directions
        foreach (var (laFp, frFp) in new[] { (Pre12, NetcodeFingerprint.Pre6Shared), (NetcodeFingerprint.Pre6Shared, Pre12) })
        {
            var (w, la, fr, ls, fs) = Two();
            var (paired, _, _) = await Try(w, la, fr, (a, b) => { ls.Nets[a] = laFp; fs.Nets[b] = frFp; });
            Assert.False(paired);
        }
    }

    [Fact]
    public async Task ExactMathAndPre5_AreStillIgnored_AcrossServers()
    {
        var (w, la, fr, ls, fs) = Two();
        var (on, _, _) = await Try(w, la, fr, (a, b) => { ls.Nets[a] = NetcodeFingerprint.Pre7SharedExactMathOn; fs.Nets[b] = NetcodeFingerprint.Pre7SharedExactMathOff; });
        Assert.True(on);
        var (w2, la2, fr2, ls2, fs2) = Two();
        var (pre5, _, _) = await Try(w2, la2, fr2, (a, b) => { ls2.Nets[a] = NetcodeFingerprint.Pre5Shared; fs2.Nets[b] = NetcodeFingerprint.Pre6Shared; });
        Assert.True(pre5);
    }

    [Fact]
    public async Task APeerWithNoField_IsUnknown_AndStillPairs_BackwardCompatible()
    {
        // the peer predates the field: it sends no "nets" at all
        var (w, la, fr, ls, fs) = Two(frSends: false);
        var (paired, _, _) = await Try(w, la, fr, (a, b) => { ls.Nets[a] = Pre12; fs.Nets[b] = NetcodeFingerprint.Pre7SharedExactMathOn; });
        Assert.True(paired);
        Assert.Equal(0, la.Mm.NetcodeBlocks + fr.Mm.NetcodeBlocks);
        // and the other way round: this server is the old one
        var (w2, la2, fr2, ls2, fs2) = Two(laSends: false);
        var (paired2, _, _) = await Try(w2, la2, fr2, (a, b) => { ls2.Nets[a] = Pre12; fs2.Nets[b] = Pre12; });
        Assert.True(paired2);
    }

    [Fact]
    public async Task APlayerWithNoFingerprint_OnANewPeer_IsUnknown_AndStillPairs()
    {
        var (w, la, fr, ls, _) = Two();
        var (paired, _, _) = await Try(w, la, fr, (a, _) => { ls.Nets[a] = Pre12; });    // the peer has no value for its player
        Assert.True(paired);
    }

    [Fact]
    public async Task RequireRemoteNetcode_KeepsAnOlderPeersPlayersOut_ButNotANewPeersOrLocalOnes()
    {
        var (w, la, fr, ls, fs) = Two(frSends: false, laRequires: true);
        var (paired, _, _) = await Try(w, la, fr, (a, b) => { ls.Nets[a] = Pre12; });
        Assert.False(paired);
        var (w2, la2, fr2, ls2, fs2) = Two(laRequires: true);
        var (paired2, _, _) = await Try(w2, la2, fr2, (a, b) => { ls2.Nets[a] = Pre12; fs2.Nets[b] = Pre12; });
        Assert.True(paired2);
        var (w3, la3, fr3, ls3, fs3) = Two(laRequires: true);
        var (paired3, _, _) = await Try(w3, la3, fr3, (a, b) => { ls3.Nets[a] = Pre12; });   // a new peer, but its player reported nothing
        Assert.False(paired3);
    }

    // ---------------- what goes on the wire ----------------

    [Fact]
    public void Export_CarriesTheFingerprintAndClientVersion_PerClient_OrNothingWithoutLookups()
    {
        var (w, la, _, ls, _) = Two();
        var a = w.Enter(la, OneOnOne, Wired());
        ls.Nets[a.Am] = Pre12; ls.Versions[a.Am] = P12 + "+abc";
        var t = Assert.Single(la.Mm.ExportTickets(w.Now()));
        Assert.Equal(new[] { Pre12 }, t.NetcodeProfiles);
        Assert.Equal(new[] { P12 + "+abc" }, t.ClientVersions);

        var (w2, old, _, _, _) = Two(laSends: false);
        w2.Enter(old, OneOnOne, Wired());
        var t2 = Assert.Single(old.Mm.ExportTickets(w2.Now()));
        Assert.Null(t2.NetcodeProfiles);
        Assert.Null(t2.ClientVersions);
    }

    [Fact]
    public void Export_AnUnknownPlayerIsAnEmptyString_AndAMalformedFingerprintIsDropped()
    {
        var (w, la, _, ls, _) = Two();
        var a = w.Enter(la, OneOnOne, Wired());
        ls.Nets[a.Am] = "n1-NOT-HEX";
        var t = Assert.Single(la.Mm.ExportTickets(w.Now()));
        Assert.Equal(new[] { "" }, t.NetcodeProfiles);
        Assert.Equal(new[] { "" }, t.ClientVersions);
    }

    [Fact]
    public void Export_ATeamSendsOneEntryPerClient()
    {
        var (w, la, _, ls, _) = Two();
        var a = w.Enter(la, 14, Wired(), team: true, partnerConn: Wired());
        ls.Nets[a.Am] = Pre12;
        var t = Assert.Single(la.Mm.ExportTickets(w.Now()));
        Assert.Equal(2, t.NetcodeProfiles!.Length);
        Assert.Equal(Pre12, t.NetcodeProfiles[0]);
        Assert.Equal("", t.NetcodeProfiles[1]);
    }

    // ---------------- NetcodeCheck.MinClientVersion across servers ----------------

    [Fact]
    public async Task OutdatedPeerClient_IsKeptOutOfRoomsHere()
    {
        var (w, la, fr, ls, fs) = Two(laMin: "0.1.0-pre.12");
        var (paired, _, _) = await Try(w, la, fr, (a, b) => { ls.Versions[a] = P12; fs.Versions[b] = P11; });
        Assert.False(paired);
    }

    [Fact]
    public async Task UpToDatePeerClient_Pairs()
    {
        var (w, la, fr, ls, fs) = Two(laMin: "0.1.0-pre.12");
        var (paired, _, _) = await Try(w, la, fr, (a, b) => { ls.Versions[a] = P12; fs.Versions[b] = P12 + "+build"; });
        Assert.True(paired);
    }

    [Fact]
    public async Task WhicheverServerHosts_ItsMinimumAppliesToThePeersPlayers()
    {
        // fr hosts and enforces: la's outdated player is kept out, whatever la's own settings are
        var (w, la, fr, ls, fs) = Two(frMin: "0.1.0-pre.12", laHosts: false);
        var (paired, _, _) = await Try(w, la, fr, (a, b) => { ls.Versions[a] = P11; fs.Versions[b] = P12; });
        Assert.False(paired);
        // ...and an up-to-date one pairs
        var (w2, la2, fr2, ls2, fs2) = Two(frMin: "0.1.0-pre.12", laHosts: false);
        var (ok, _, _) = await Try(w2, la2, fr2, (a, b) => { ls2.Versions[a] = P12; fs2.Versions[b] = P12; });
        Assert.True(ok);
    }

    [Fact]
    public async Task APeerThatSendsNoClientVersion_IsNotRefused_ByDefault()
    {
        var (w, la, fr, ls, fs) = Two(frSends: false, laMin: "0.1.0-pre.12");
        var (paired, _, _) = await Try(w, la, fr, (a, b) => { ls.Versions[a] = P12; });
        Assert.True(paired);
    }

    [Fact]
    public async Task RequireRemoteNetcode_AlsoNeedsAClientVersion_WhenAMinimumIsSet()
    {
        var (w, la, fr, ls, fs) = Two(laMin: "0.1.0-pre.12", laRequires: true);
        var (paired, _, _) = await Try(w, la, fr, (a, b) => { ls.Versions[a] = P12; fs.Nets[b] = Pre12; ls.Nets[a] = Pre12; });   // fingerprint but no version
        Assert.False(paired);
        var (w2, la2, fr2, ls2, fs2) = Two(laMin: "0.1.0-pre.12", laRequires: true);
        var (ok, _, _) = await Try(w2, la2, fr2, (a, b) => { ls2.Versions[a] = P12; fs2.Versions[b] = P12; fs2.Nets[b] = Pre12; ls2.Nets[a] = Pre12; });
        Assert.True(ok);
    }

    [Fact]
    public async Task AnotherProductsVersionOnATicket_IsNotJudged()
    {
        var (w, la, fr, ls, fs) = Two(laMin: "0.1.0-pre.12");
        var (paired, _, _) = await Try(w, la, fr, (a, b) => { ls.Versions[a] = P12; fs.Versions[b] = "server-infinite/0.7.0+34ff79a"; });
        Assert.True(paired);
    }

    [Fact]
    public async Task OffByDefault_ChangesNothing()
    {
        var (w, la, fr, ls, fs) = Two();
        var (paired, _, _) = await Try(w, la, fr, (a, b) => { ls.Versions[a] = P12; fs.Versions[b] = "exvs2-client/0.0.1"; });
        Assert.True(paired);
    }
}
