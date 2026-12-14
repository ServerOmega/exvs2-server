using System.Text.Json.Nodes;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-13 auto-pause] A peer that is not on this server's build is paused (no tickets, offers or rooms) and peering resumes by
// itself once its descriptor shows the same build. Rule: FedVersionGate; wiring: FederationNode.OfferDescriptor / RefreshDescriptorsAsync.
public class FedVersionGateRuleTests
{
    private const string Me = "0.7.0+3271299";

    [Theory]
    [InlineData("0.7.0+3271299", true)]                  // same build
    [InlineData("0.7.0+3271299e3ad8c1b25e0bb", true)]    // long sha, same first 7
    [InlineData("server-infinite/0.7.0+3271299", true)]  // a presence-style value
    [InlineData("0.7.0", true)]                          // commit unknown on their side: nothing to compare
    [InlineData("0.7.0+34ff79a", false)]                 // same release, another merge
    [InlineData("0.6.9+3271299", false)]                 // older release
    [InlineData("0.8.0+3271299", false)]                 // newer release
    [InlineData("", false)]                              // missing
    [InlineData(null, false)]
    [InlineData("unknown", false)]                       // not a version
    [InlineData("+3271299", false)]
    public void Strict_JudgesPeerVersion(string? peer, bool ok) => Assert.Equal(ok, FedVersionGate.Check(Me, peer).Ok);

    [Fact]
    public void Reasons_SayWhatDiffers()
    {
        Assert.Contains("an older release", FedVersionGate.Check(Me, "0.6.9+3271299").Reason);
        Assert.Contains("a newer release", FedVersionGate.Check(Me, "0.10.0+3271299").Reason);   // 10 > 7, not a string compare
        Assert.Contains("build 34ff79a", FedVersionGate.Check(Me, "0.7.0+34ff79a").Reason);
        Assert.Contains("no usable server version", FedVersionGate.Check(Me, "").Reason);
    }

    [Fact]
    public void RequireSameBuildOff_ReleaseLineAloneDecides()
    {
        Assert.True(FedVersionGate.Check(Me, "0.7.0+34ff79a", requireSameBuild: false).Ok);
        Assert.False(FedVersionGate.Check(Me, "0.8.0+3271299", requireSameBuild: false).Ok);
        Assert.False(FedVersionGate.Check(Me, "", requireSameBuild: false).Ok);
    }

    [Theory]
    [InlineData("0.7.0")]            // this server has no commit (built from a zip): the release line alone
    [InlineData("0.7.0+34ff79a")]
    public void ThisServerWithoutCommit_NeverComparesCommits(string peer) => Assert.True(FedVersionGate.Check("0.7.0", peer).Ok);

    [Theory]
    [InlineData("")]
    [InlineData("test")]            // a hand-made build: this server can't tell, so it never pauses anyone
    public void ThisServerUnreadable_NeverPauses(string local) => Assert.True(FedVersionGate.Check(local, "0.1.0+abcdef1").Ok);
}

public class FederationVersionGateTests
{
    private const uint OneOnOne = 20;
    private const string V1 = "0.7.0+3271299", V2 = "0.7.0+aaaaaaa";
    private int _restarts;

    private static PlayerConn Wired() => new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 };

    private static FedServer Add(FedWorld w, string name, int block, string version, Action<FederationConfigurations>? tweak = null)
    {
        var s = w.Add(name, block, tweak: tweak);
        s.Version = version;
        return s;
    }

    /// <summary>Restart one server like systemd would, on another build: new node, same key, its peer cache, a later clock second (new seq).</summary>
    private void Restart(FedWorld w, FedServer s, string version)
    {
        var cache = s.Node.PeerCache();
        s.Version = version;
        var shift = TimeSpan.FromSeconds(2 * ++_restarts);
        s.Node = new FederationNode(s.Cfg, s.Mm, s.Key, w.Board.For(s.Url), s.Block, version, "IB-1.13-b106547", w.Now,
            utc: () => DateTimeOffset.UtcNow + shift, log: m => { lock (s.Log) s.Log.Add(m); });
        s.Node.LoadPeerCache(cache);
        w.Board.Nodes[s.Url] = s.Node;
    }

    private static FedPeer PeerOf(FedServer s, FedServer o) => s.Node.Peers.Single(p => p.ServerId == o.Key.ServerId);
    private static int Count(FedServer s, string text) { lock (s.Log) return s.Log.Count(l => l.Contains(text)); }

    private static JsonObject StatusPeer(FedServer s, FedServer o) =>
        s.Node.StatusJson()["peers"]!.AsArray().Select(x => x!.AsObject()).Single(x => (string?)x["serverId"] == o.Key.ServerId);

    // ---------------- older / other build: paused ----------------

    [Theory]
    [InlineData("0.7.0+bbbbbbb", "another merge of the same release")]
    [InlineData("0.6.0+3271299", "an older release")]
    [InlineData("", "no version at all")]
    public async Task PeerOnAnotherBuild_IsPaused_NoTicketsOffersOrRooms(string peerVersion, string why)
    {
        _ = why;
        var w = new FedWorld();
        var la = Add(w, "la", 101, V1);
        var fr = Add(w, "fr", 202, peerVersion);
        w.Start();
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(6);

        Assert.Null(w.Room(la, a.Node));      // two waiting 1v1s that WOULD pair across servers on one build
        Assert.Null(w.Room(fr, b.Node));
        var p = PeerOf(la, fr);
        Assert.True(p.Paused);
        Assert.False(p.Compatible);
        Assert.Equal(0, la.Mm.RemoteTicketCount());
        Assert.Equal(0, p.Offers);
        Assert.Equal(0, p.TicketsIn);
        Assert.Empty(la.Node.LinkedPeerIds());
        Assert.False(la.Node.PeerUp(fr.Key.ServerId));
        Assert.Null(la.Node.RoomHomePeer(fr.Block << 19));

        // the operator view: paused, why, since when, still reachable (its descriptor answers)
        var st = StatusPeer(la, fr);
        Assert.True((bool)st["paused"]!);
        Assert.False((bool)st["compatible"]!);
        Assert.Contains("this server runs", (string)st["pauseReason"]!);
        Assert.NotNull(st["pausedSince"]);
        Assert.True((bool)st["reachable"]!);
        Assert.Equal(1, (int)la.Node.StatusJson()["pausedPeers"]!);
        Assert.Equal(V1, (string)la.Node.StatusJson()["version"]!);

        // logged once on the transition, not every round
        Assert.Equal(1, Count(la, "PAUSED"));
        Assert.Contains("this server runs", la.Log.Single(l => l.Contains("PAUSED")));
        Assert.Equal(0, Count(la, "RESUMED"));
    }

    [Fact]
    public async Task Paused_TheOutdatedSideKeepsSendingTickets_TheyAreIgnoredAndNothingIsOfferedBack()
    {
        // fr is a build WITHOUT the gate (RequireMatchingVersion off) on an older commit: it keeps pushing tickets and may even
        // consider la fine; la must ignore them, answer with an empty batch and never take an offer
        var w = new FedWorld();
        var la = Add(w, "la", 101, V1);
        var fr = Add(w, "fr", 202, "0.7.0+bbbbbbb", c => c.RequireMatchingVersion = false);
        w.Start();
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(8);
        Assert.Null(w.Room(la, a.Node));
        Assert.Null(w.Room(fr, b.Node));
        Assert.True(PeerOf(la, fr).Paused);
        Assert.False(PeerOf(fr, la).Paused);   // the ungated side still thinks all is well
        Assert.Equal(0, la.Mm.RemoteTicketCount());
        Assert.Equal(0, fr.Mm.RemoteTicketCount());   // la sent it no tickets
        Assert.Equal(0, PeerOf(fr, la).Offers + PeerOf(la, fr).Offers);
    }

    [Fact]
    public async Task GateOff_DifferentVersionsStillCrossMatch()
    {
        var w = new FedWorld();
        var la = Add(w, "la", 101, V1, c => c.RequireMatchingVersion = false);
        var fr = Add(w, "fr", 202, "0.6.0+bbbbbbb", c => c.RequireMatchingVersion = false);
        w.Start();
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(6);
        Assert.NotNull(w.Room(la, a.Node));
        Assert.NotNull(w.Room(fr, b.Node));
        Assert.False(PeerOf(la, fr).Paused);
        Assert.Equal(0, Count(la, "PAUSED"));
    }

    [Fact]
    public async Task RequireSameBuildOff_OtherCommitOfTheSameRelease_Matches_OtherRelease_Paused()
    {
        var w = new FedWorld();
        var la = Add(w, "la", 101, V1, c => c.RequireSameBuild = false);
        var fr = Add(w, "fr", 202, "0.7.0+bbbbbbb", c => c.RequireSameBuild = false);
        var tw = Add(w, "tw", 303, "0.8.0+bbbbbbb", c => c.RequireSameBuild = false);
        w.Start();
        await w.Pump(2);
        Assert.False(PeerOf(la, fr).Paused);
        Assert.True(PeerOf(la, tw).Paused);
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(6);
        Assert.NotNull(w.Room(la, a.Node));
        Assert.NotNull(w.Room(fr, b.Node));
    }

    [Fact]
    public async Task SameBuildOnBothSides_MatchesAsBefore()
    {
        var w = new FedWorld();
        var la = Add(w, "la", 101, V1);
        var fr = Add(w, "fr", 202, V1);
        w.Start();
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(6);
        Assert.NotNull(w.Room(la, a.Node));
        Assert.NotNull(w.Room(fr, b.Node));
        Assert.Equal(0, Count(la, "PAUSED") + Count(fr, "PAUSED"));
        Assert.False((bool)StatusPeer(la, fr)["paused"]!);
    }

    // ---------------- the peer updates: resumes by itself ----------------

    [Fact]
    public async Task PeerUpdates_ResumesWithoutTouchingTheUpdatedServer_AndMatchingWorksAgain()
    {
        var w = new FedWorld();
        var la = Add(w, "la", 101, V1);
        var fr = Add(w, "fr", 202, "0.7.0+bbbbbbb");
        w.Start();
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(6);
        Assert.Null(w.Room(la, a.Node));
        Assert.True(PeerOf(la, fr).Paused);
        Assert.True(PeerOf(fr, la).Paused);   // both run the gate: each pauses the other

        // fr is deployed (restart on la's build); la is NOT restarted, reconfigured or told anything
        var laNode = la.Node;
        Restart(w, fr, V1);
        await w.Pump(6);

        Assert.Same(laNode, la.Node);
        Assert.False(PeerOf(la, fr).Paused);
        Assert.True(PeerOf(la, fr).Compatible);
        Assert.False(PeerOf(fr, la).Paused);
        Assert.NotNull(w.Room(la, a.Node));      // the searches that were waiting meanwhile pair
        Assert.NotNull(w.Room(fr, b.Node));
        Assert.Equal(1, Count(la, "PAUSED"));
        Assert.Equal(1, Count(la, "RESUMED"));
        Assert.Contains(V1, la.Log.Single(l => l.Contains("RESUMED")));
        var st = StatusPeer(la, fr);
        Assert.False((bool)st["paused"]!);
        Assert.Null(st["pauseReason"]);
        Assert.Null(st["pausedSince"]);
        Assert.Equal(0, (int)la.Node.StatusJson()["pausedPeers"]!);
    }

    [Fact]
    public async Task PeerUpdates_SeenByThePollAlone_WhenItNeverCallsUs()
    {
        // the updated peer is silent (its calls to us are cut): la finds out only by reading its descriptor again
        var w = new FedWorld();
        var la = Add(w, "la", 101, V1, c => c.PausedPollSeconds = 15);
        var fr = Add(w, "fr", 202, "0.7.0+bbbbbbb");
        w.Start();
        await w.Pump(3);
        Assert.True(PeerOf(la, fr).Paused);
        Restart(w, fr, V1);
        w.Board.Cut.Add((fr.Url, la.Url));
        await w.Pump(2);
        Assert.True(PeerOf(la, fr).Paused);          // inside the poll interval: not asked again yet (quiet)
        w.Offset += 16;
        await w.Pump(1);
        Assert.False(PeerOf(la, fr).Paused);          // one poll later it is back
        Assert.Equal(1, Count(la, "RESUMED"));
    }

    [Fact]
    public async Task PausedPeerRestarting_IsPolledSoonAfterItComesBack_NotBackedOffToMinutes()
    {
        var w = new FedWorld();
        var la = Add(w, "la", 101, V1, c => c.PausedPollSeconds = 15);
        var fr = Add(w, "fr", 202, "0.7.0+bbbbbbb");
        w.Start();
        await w.Pump(3);
        Assert.True(PeerOf(la, fr).Paused);
        // the deploy takes the peer down for a while: failed polls must not stretch the retry beyond the poll interval
        w.Board.Down.Add(fr.Url);
        for (var i = 0; i < 6; i++) { w.Offset += 16; await w.Pump(1); }
        Assert.True(PeerOf(la, fr).Paused);
        Restart(w, fr, V1);
        w.Board.Down.Remove(fr.Url);
        w.Board.Cut.Add((fr.Url, la.Url));
        w.Offset += 16;
        await w.Pump(1);
        Assert.False(PeerOf(la, fr).Paused);
        Assert.Equal(1, Count(la, "PAUSED"));          // the failed polls did not log again
    }

    [Fact]
    public async Task RollingRestart_SameBuild_NeverPauses()
    {
        var w = new FedWorld();
        var la = Add(w, "la", 101, V1);
        var fr = Add(w, "fr", 202, V1);
        w.Start();
        await w.Pump(2);
        w.Board.Down.Add(fr.Url);                       // a 30 s restart: unreachable, not outdated
        w.Offset += 30;
        await w.Pump(3);
        Assert.False(PeerOf(la, fr).Paused);
        w.Board.Down.Remove(fr.Url);
        Restart(w, fr, V1);
        await w.Pump(3);
        Assert.False(PeerOf(la, fr).Paused);
        Assert.Equal(0, Count(la, "PAUSED") + Count(fr, "PAUSED"));
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(6);
        Assert.NotNull(w.Room(la, a.Node));
        Assert.NotNull(w.Room(fr, b.Node));
    }

    [Fact]
    public async Task UpdatedServerRestartsWithAStaleCache_NoPauseOrResumeNoise()
    {
        // both start on V2 while la's cache still holds fr's old (V1) descriptor: the cache is only a fallback, re-read on the first
        // round, so la must not log a pause for it
        var w = new FedWorld();
        var la = Add(w, "la", 101, V1);
        var fr = Add(w, "fr", 202, V1);
        w.Start();
        await w.Pump(2);
        var laCache = la.Node.PeerCache();
        Restart(w, fr, V2);
        la.Version = V2;
        var shift = TimeSpan.FromSeconds(2 * ++_restarts);
        la.Node = new FederationNode(la.Cfg, la.Mm, la.Key, w.Board.For(la.Url), la.Block, V2, "IB-1.13-b106547", w.Now,
            utc: () => DateTimeOffset.UtcNow + shift, log: m => { lock (la.Log) la.Log.Add(m); });
        la.Node.LoadPeerCache(laCache);
        w.Board.Nodes[la.Url] = la.Node;
        Assert.True(PeerOf(la, fr).Paused);            // safe until it is read again
        await w.Pump(3);
        Assert.False(PeerOf(la, fr).Paused);
        Assert.Equal(0, Count(la, "PAUSED") + Count(la, "RESUMED"));
    }

    // ---------------- mixed cluster ----------------

    [Fact]
    public async Task MixedCluster_UpToDatePeerMatchesNormally_OutdatedPeerIsPaused_ThenJoinsAfterUpdate()
    {
        var w = new FedWorld();
        var la = Add(w, "la", 101, V1);
        var fr = Add(w, "fr", 202, V1);
        var tw = Add(w, "tw", 303, V2);                 // not updated
        w.Start();
        var a = w.Enter(la, OneOnOne, Wired());
        var c = w.Enter(tw, OneOnOne, Wired());          // would be la's partner on one build; waits longer
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(8);

        Assert.True(PeerOf(la, tw).Paused);
        Assert.True(PeerOf(fr, tw).Paused);
        Assert.True(PeerOf(tw, la).Paused);
        Assert.False(PeerOf(la, fr).Paused);
        var ra = w.Room(la, a.Node); var rb = w.Room(fr, b.Node);
        Assert.NotNull(ra);                              // la and fr are up to date: cross-match as always
        Assert.NotNull(rb);
        Assert.Equal(ra!.RoomId, rb!.RoomId);
        Assert.Null(w.Room(tw, c.Node));                 // tw's player is alone
        Assert.Equal(0, tw.Mm.RemoteTicketCount());
        Assert.Equal(0, PeerOf(la, tw).Offers + PeerOf(fr, tw).Offers);
        Assert.Equal(1, (int)la.Node.StatusJson()["pausedPeers"]!);
        Assert.Equal(new[] { fr.Key.ServerId }, la.Node.LinkedPeerIds());

        // tw deploys V1; a new la player pairs with it, nobody was restarted but tw
        Restart(w, tw, V1);
        var d = w.Enter(la, OneOnOne, Wired());
        await w.Pump(8);
        Assert.False(PeerOf(la, tw).Paused);
        Assert.False(PeerOf(fr, tw).Paused);
        Assert.NotNull(w.Room(tw, c.Node));
        Assert.NotNull(w.Room(la, d.Node));
        Assert.Equal(2, la.Node.LinkedPeerIds().Count);
    }
}
