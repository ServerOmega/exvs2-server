using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-11-23 federation trust T0] The match log across two federated servers (in-memory switchboard).</summary>
public sealed class FedMatchLogFederationTests : IDisposable
{
    private const uint OneOnOne = 20;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fedlog-fed-" + Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static PlayerConn Wired() => new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 };

    private FedResultWatch Attach(FedServer s)
    {
        var cfg = new FedMatchLogConfigurations { Enabled = true };
        s.Cfg.MatchLog = cfg;
        var w = new FedResultWatch(new FedMatchLog(Path.Combine(_root, s.Name), s.Key, cfg), s.Key, cfg);
        s.Node.Watch = w;
        return w;
    }

    private (FedWorld W, FedServer La, FedServer Fr) Two()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101);
        var fr = w.Add("fr", 202);
        w.Start();
        return (w, la, fr);
    }

    private static async Task<(FedServer Host, FedServer Home, uint Room, uint HostAm, uint HomeAm)> Match(FedWorld w, FedServer la, FedServer fr)
    {
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(4);
        var ra = w.Room(la, a.Node);
        Assert.NotNull(ra);
        Assert.True(Matchmaker.IsFedRoomId(ra!.RoomId));
        var host = w.Servers.Single(s => s.Mm.FedCounters().Committed == 1);
        var home = w.Servers.Single(s => s != host);
        return (host, home, ra.RoomId, host == la ? a.Am : b.Am, host == la ? b.Am : a.Am);
    }

    [Fact]
    public async Task CrossServerMatch_BothHomesClaim_HostVerifies_AndRecordsAreOnDisk()
    {
        var (w, la, fr) = Two();
        var wl = Attach(la);
        var wf = Attach(fr);
        var (host, home, room, hostAm, homeAm) = await Match(w, la, fr);
        var hw = host == la ? wl : wf;
        var mw = host == la ? wf : wl;
        await w.Pump(1);   // write the queued records
        Assert.Equal(1, hw.RecordsLogged);   // built at commit
        Assert.Equal(1, mw.RecordsLogged);   // verified at commit
        Assert.Equal(1, hw.RecordsWrittenAtCommit);   // [fed-release] on disk at the commit itself, not on a later tick
        Assert.Equal(1, mw.RecordsWrittenAtCommit);

        host.Node.ResultSaved(hostAm, room, win: true, "h-host");
        home.Node.ResultSaved(homeAm, room, win: false, "h-home");
        await w.Pump(3);
        Assert.Equal(1, mw.ForwardAcked);
        Assert.Equal(1, hw.ClaimsFromPeers);
        Assert.Equal(1, hw.VerifiedCount);
        Assert.Equal(0, hw.DisputedCount + hw.IncompleteCount);
        // the home decides nothing about a room it didn't host
        Assert.Equal(0, mw.VerifiedCount + mw.DisputedCount + mw.IncompleteCount);
        var st = host.Node.StatusJson()["matchLog"]!;
        Assert.Equal(1, (long)st["agree"]!);
        Assert.Equal(home.Key.ServerId, (string?)st["peers"]![0]!["serverId"]);
        Assert.True(hw.Log.Verify().Ok);
        Assert.True(mw.Log.Verify().Ok);
    }

    [Fact]
    public async Task CrossServerMatch_BothClaimTheWin_IsAMismatch_StatsUntouched()
    {
        var (w, la, fr) = Two();
        var wl = Attach(la);
        var wf = Attach(fr);
        var (host, home, room, hostAm, homeAm) = await Match(w, la, fr);
        var hw = host == la ? wl : wf;
        var before = (host.Mm.FedCounters(), home.Mm.FedCounters());
        host.Node.ResultSaved(hostAm, room, win: true, "");
        home.Node.ResultSaved(homeAm, room, win: true, "");
        await w.Pump(3);
        Assert.Equal(1, hw.DisputedCount);
        Assert.Equal(0, hw.VerifiedCount);
        // watch only: the matchmakers' own counters / rooms are exactly as before
        Assert.Equal(before, (host.Mm.FedCounters(), home.Mm.FedCounters()));
    }

    [Fact]
    public async Task HostRestart_KeepsTheRecord_AndStillVerifiesLateClaims()
    {
        var (w, la, fr) = Two();
        var wl = Attach(la);
        var wf = Attach(fr);
        var (host, home, room, hostAm, homeAm) = await Match(w, la, fr);
        host.Node.ResultSaved(hostAm, room, win: false, "");
        await w.Pump(1);
        // host restarts: a new watch on the same directory (memory is gone, the log is not)
        var cfg = host.Cfg.MatchLog;
        var reopened = new FedResultWatch(new FedMatchLog(Path.Combine(_root, host.Name), host.Key, cfg), host.Key, cfg);
        host.Node.Watch = reopened;
        Assert.Equal(1, (int)reopened.StatusJson()["pending"]!);
        home.Node.ResultSaved(homeAm, room, win: true, "");
        await w.Pump(3);
        Assert.Equal(1, reopened.VerifiedCount);
        Assert.True(reopened.Log.Verify().Ok);
    }

    [Fact]
    public async Task HomeRestart_ResendsItsClaim_HostDedupes()
    {
        var (w, la, fr) = Two();
        var wl = Attach(la);
        var wf = Attach(fr);
        var (host, home, room, hostAm, homeAm) = await Match(w, la, fr);
        var hw = host == la ? wl : wf;
        home.Node.ResultSaved(homeAm, room, win: true, "");
        await w.Pump(2);
        Assert.Equal(1, hw.ClaimsFromPeers);
        // home restarts: claims of the last window are sent again
        var cfg = home.Cfg.MatchLog;
        var reopened = new FedResultWatch(new FedMatchLog(Path.Combine(_root, home.Name), home.Key, cfg), home.Key, cfg);
        home.Node.Watch = reopened;
        await w.Pump(2);
        Assert.Equal(1, reopened.ForwardAcked);
        Assert.Equal(1, hw.ClaimsFromPeers);
        Assert.Equal(1, hw.ClaimsDuplicate);
        host.Node.ResultSaved(hostAm, room, win: false, "");
        await w.Pump(2);
        Assert.Equal(1, hw.VerifiedCount);
    }

    [Fact]
    public async Task PeerWithoutMatchLog_ClaimIsDroppedQuietly_RoomsUnaffected()
    {
        var (w, la, fr) = Two();
        var (host, home, room, _, homeAm) = await Match(w, la, fr);
        var mw = Attach(home);   // only the home has the log; the host is "off" (or an older build)
        home.Node.ResultSaved(homeAm, room, win: true, "");
        await w.Pump(2);
        Assert.Equal(1, mw.ForwardUnsupported);
        Assert.Equal(0, mw.ForwardAcked);
        Assert.Equal(0, (int)mw.StatusJson()["forwardWaiting"]!);
    }

    [Fact]
    public async Task ForgedClaims_AreRefused()
    {
        var (w, la, fr) = Two();
        var wl = Attach(la);
        var wf = Attach(fr);
        var (host, home, room, hostAm, homeAm) = await Match(w, la, fr);
        var hw = host == la ? wl : wf;
        JsonObject Claim(string by, string gid, FedKey signer)
        {
            var c = new JsonObject
            {
                ["type"] = "exvs2.result-claim", ["v"] = 1, ["by"] = by, ["host"] = host.Key.ServerId, ["roomId"] = room, ["matchId"] = "",
                ["gid"] = gid, ["outcome"] = "loss", ["resultHash"] = "", ["at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ["src"] = "local",
            };
            c["sig"] = signer.Sign(FedCanonical.Bytes(c));
            return c;
        }
        // the home claims a loss for the HOST's player
        var (ok1, b1, _) = await home.Node.CallPeerAsync(host.Key.ServerId, "/claim", new JsonObject { ["claim"] = Claim(home.Key.ServerId, $"{host.Key.ServerId}/{hostAm}", home.Key) });
        Assert.False(ok1);
        Assert.Contains("not its own player", (string?)b1?["error"]);
        // a claim signed by another key
        var (ok2, b2, _) = await home.Node.CallPeerAsync(host.Key.ServerId, "/claim", new JsonObject { ["claim"] = Claim(home.Key.ServerId, $"{home.Key.ServerId}/{homeAm}", FedKey.Create()) });
        Assert.False(ok2);
        Assert.Contains("signature", (string?)b2?["error"]);
        Assert.Equal(2, hw.ClaimsRejected);
        Assert.Equal(0, hw.ClaimsFromPeers);
    }

    [Fact]
    public async Task PeersCanPullTheLog_AndVerifyItWithTheHostsKey()
    {
        var (w, la, fr) = Two();
        var wl = Attach(la);
        var wf = Attach(fr);
        var (host, home, room, hostAm, homeAm) = await Match(w, la, fr);
        host.Node.ResultSaved(hostAm, room, win: true, "");
        home.Node.ResultSaved(homeAm, room, win: false, "");
        await w.Pump(3);
        var (ok, body, err) = await home.Node.FetchPeerLogAsync(host.Key.ServerId, 1, 100);
        Assert.True(ok, err);
        var entries = body!["entries"]!.AsArray().Select(e => e!.AsObject()).ToList();
        Assert.Equal(4, entries.Count);   // record, own claim, peer claim, verdict
        var prev = FedMatchLog.Genesis;
        for (var i = 0; i < entries.Count; i++)
        {
            Assert.True(FedMatchLog.Check(entries[i], i + 1, prev, host.Key.PublicSpki, out var e), e);
            prev = FedMatchLog.HashOf(entries[i]);
        }
        Assert.Equal(prev, (string?)body["head"]!["hash"]);
        Assert.Equal("verdict", (string?)entries[^1]["kind"]);
        Assert.Equal("verified", (string?)entries[^1]["body"]!["verdict"]);
        // the record entry is the host's own signed match record, unchanged
        var rec = entries[0]["body"]!.AsObject();
        Assert.True(FedKey.Verify(host.Key.PublicSpki, FedCanonical.Bytes(rec), (string?)rec["sig"]));
    }

    // ---- [2026-11-23 fed-lab] adversarial cases found by the box federation lab (fed-lab/RESULTS-2026-11-23.md) ----

    private static string Roster()
    {
        using var ms = new MemoryStream();
        ProtoBuf.Serializer.Serialize(ms, new nue.protocol.mms.Client { NodeId = 4_242_001, PcbSerial = "FORGE", LocId = "FORGE" });
        return FedB64.Url(ms.ToArray());
    }

    private static JsonObject RecordOf(FedResultWatch w) =>
        w.Log.ReadAll().First(e => (string?)e["kind"] == "match-record")["body"]!.AsObject();

    /// <summary>A peer signs a record for a room that never happened and sends it in a commit with no tickets:
    /// the home took no seat, so nothing may be logged.</summary>
    [Fact]
    public async Task CommitWithNoTickets_DoesNotLogTheHostsRecord()
    {
        var (w, la, fr) = Two();
        var wl = Attach(la);
        var wf = Attach(fr);
        var (host, home, room, _, _) = await Match(w, la, fr);
        var hw = host == la ? wl : wf;
        var mw = host == la ? wf : wl;
        await w.Pump(1);
        Assert.Equal(1, mw.RecordsLogged);
        var fake = (uint)(room ^ 0x40);
        var rec = RecordOf(hw).DeepClone().AsObject();
        rec.Remove("sig");
        rec["roomId"] = fake;
        rec["matchId"] = "fabricated-" + fake.ToString("x8");
        rec["sig"] = host.Key.Sign(FedCanonical.Bytes(rec));
        foreach (var tickets in new[] { new JsonArray(), new JsonArray("no-such-ticket") })
        {
            var (ok, _, err) = await host.Node.CallPeerAsync(home.Key.ServerId, "/commit", new JsonObject
            {
                ["offerId"] = Guid.NewGuid().ToString("n"), ["host"] = host.Key.ServerId, ["roomId"] = fake,
                ["clients"] = new JsonArray(new JsonObject { ["c"] = Roster(), ["g"] = 0 }), ["tickets"] = tickets, ["record"] = rec.DeepClone(),
            });
            Assert.True(ok, err);
        }
        await w.Pump(2);
        Assert.Equal(1, mw.RecordsLogged);   // still only the real match
        Assert.DoesNotContain(mw.Log.ReadAll(), e => (string?)e["body"]?["matchId"] == (string?)rec["matchId"]);
    }

    /// <summary>A validly signed claim whose roomId names another room of this host but whose matchId names a real
    /// match must not count toward that match.</summary>
    [Fact]
    public async Task ClaimWithAnotherRoomsMatchId_DoesNotCountForThatMatch()
    {
        var (w, la, fr) = Two();
        var wl = Attach(la);
        var wf = Attach(fr);
        var (host, home, room, hostAm, homeAm) = await Match(w, la, fr);
        var hw = host == la ? wl : wf;
        await w.Pump(1);
        var matchId = (string?)RecordOf(hw)["matchId"];
        var c = new JsonObject
        {
            ["type"] = "exvs2.result-claim", ["v"] = 1, ["by"] = home.Key.ServerId, ["host"] = host.Key.ServerId, ["roomId"] = room ^ 0x40u,
            ["matchId"] = matchId, ["gid"] = $"{home.Key.ServerId}/{homeAm}", ["outcome"] = "loss", ["resultHash"] = "",
            ["at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ["src"] = "local",
        };
        c["sig"] = home.Key.Sign(FedCanonical.Bytes(c));
        var (ok, _, err) = await home.Node.CallPeerAsync(host.Key.ServerId, "/claim", new JsonObject { ["claim"] = c });
        Assert.True(ok, err);   // accepted at intake (signed by the sender, its own player, a room id of this host)...
        host.Node.ResultSaved(hostAm, room, win: true, "");
        await w.Pump(3);
        Assert.Equal(0, hw.VerifiedCount);   // ...but the real match still waits for a claim from the home's side
        Assert.Equal(1, (int)hw.StatusJson()["pending"]!);
        Assert.Equal(1, (int)hw.StatusJson()["noRecordWaiting"]!);   // parked under the room it names
        home.Node.ResultSaved(homeAm, room, win: false, "");
        await w.Pump(3);
        Assert.Equal(1, hw.VerifiedCount);
    }

    /// <summary>[2026-11-23 fed-lab S6] A host that restarts must not hand out the room ids of its previous boot again
    /// (claims are matched to records by room id).</summary>
    [Fact]
    public async Task HostRestart_DoesNotReuseCrossRoomIds()
    {
        var old = Matchmaker.FedRoomSeqSeed;
        try
        {
            Matchmaker.FedRoomSeqSeed = () => 1000;   // first boot
            var (w1, la1, fr1) = Two();
            var (_, _, room1, _, _) = await Match(w1, la1, fr1);
            Matchmaker.FedRoomSeqSeed = () => 1060;   // the same servers a minute later (fresh processes)
            var (w2, la2, fr2) = Two();
            var (_, _, room2, _, _) = await Match(w2, la2, fr2);
            Assert.NotEqual(room1, room2);
            Assert.Equal(1001u, room1 & 0x7FFFFu);
            Assert.Equal(1061u, room2 & 0x7FFFFu);
        }
        finally { Matchmaker.FedRoomSeqSeed = old; }
    }
}
