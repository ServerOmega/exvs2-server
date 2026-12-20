using Exvs2.Master.Protocol;
using Xunit;

namespace MasterServer.Tests;

public class BanLogTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("banlog-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private BanLog NewLog(string name, string issuer)
    {
        var log = BanLog.Load(Path.Combine(_dir, name + ".json"), issuer);
        log.Clock = () => new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        return log;
    }

    [Fact]
    public void LocalCardBan_IpBan_AndTimeout_TellThePlayer()
    {
        var log = NewLog("local", "srv1-aaaaaaaaaaaaaaaaaaaa");
        var ban = log.Add(BanLog.ScopeLocal, BanLog.KindCardBan, "TESTCARD01", "Cheating", null);
        Assert.True(ban.Ok, ban.Error);
        var ip = log.Add(BanLog.ScopeLocal, BanLog.KindIpBan, "203.0.113.10", "Shared cabinet", null);
        Assert.True(ip.Ok, ip.Error);
        var timeout = log.Add(BanLog.ScopeLocal, BanLog.KindCardTimeout, "TESTCARD02", "Griefing.", log.Clock().AddHours(6));
        Assert.True(timeout.Ok, timeout.Error);

        var card = log.Hit(log.Clock(), new[] { ("card", "TESTCARD01") });
        Assert.NotNull(card);
        Assert.Equal("card_banned", card!.Error);
        Assert.Equal("local", card.Scope);
        Assert.Equal("Cheating", card.Reason);
        Assert.Equal("This card is banned. Reason: Cheating", card.Message);
        Assert.Null(card.Until);

        var addr = log.Hit(log.Clock(), new[] { ("ip", "203.0.113.10") });
        Assert.Equal("ip_banned", addr!.Error);
        Assert.Contains("Shared cabinet", addr.Message, StringComparison.Ordinal);

        var held = log.Hit(log.Clock(), new[] { ("card", "TESTCARD02") });
        Assert.Equal("card_timeout", held!.Error);
        Assert.Equal("2026-12-16T18:00:00Z", held.Until);
        Assert.Equal("You are timed out until 2026-12-16 18:00 UTC. Reason: Griefing.", held.Message);
        Assert.Null(log.Hit(log.Clock().AddHours(7), new[] { ("card", "TESTCARD02") }));
    }

    [Fact]
    public void UnbanAndUntimeout_ClearTheRow()
    {
        var log = NewLog("undo", "srv1-bbbbbbbbbbbbbbbbbbbb");
        var ban = log.Add(BanLog.ScopeLocal, BanLog.KindCardBan, "TESTCARD01", "Cheating", null).Row!;
        var timeout = log.Add(BanLog.ScopeLocal, BanLog.KindCardTimeout, "TESTCARD02", "Griefing.", log.Clock().AddHours(1)).Row!;
        Assert.True(log.Remove(ban.Issuer, ban.Id).Ok);
        Assert.True(log.Remove(timeout.Issuer, timeout.Id).Ok);
        Assert.Null(log.Hit(log.Clock(), new[] { ("card", "TESTCARD01") }));
        Assert.Null(log.Hit(log.Clock(), new[] { ("card", "TESTCARD02") }));
    }

    [Fact]
    public void MasterBan_PropagatesToAPeer_AndUnbanPropagatesToo()
    {
        var a = NewLog("a", "srv1-aaaaaaaaaaaaaaaaaaaa");
        var b = NewLog("b", "srv1-bbbbbbbbbbbbbbbbbbbb");
        var added = a.Add(BanLog.ScopeMaster, BanLog.KindCardBan, "TESTCARD01", "Cheating", null);
        Assert.True(added.Ok, added.Error);
        var wire = a.ExportOwn().Single();
        Assert.Equal("", wire.Subject);
        Assert.True(b.AcceptFromPeer(a.Issuer, wire, relayed: false));
        Assert.False(b.AcceptFromPeer(b.Issuer, wire, relayed: false));
        Assert.True(b.Merge(wire));
        var seen = b.Hit(b.Clock(), new[] { ("card", "TESTCARD01") });
        Assert.Equal("master_card_banned", seen!.Error);
        Assert.Equal("This card is banned on the master server list. Reason: Cheating", seen.Message);

        Assert.True(a.Remove(added.Row!.Issuer, added.Row.Id).Ok);
        var revoked = a.ExportOwn().Single();
        Assert.True(revoked.Revoked);
        Assert.True(b.Merge(revoked));
        Assert.Null(b.Hit(b.Clock(), new[] { ("card", "TESTCARD01") }));
    }

    [Fact]
    public void PeerCannotRaiseAnotherServersSequence_AndALiftFromTheOtherServerClearsIt()
    {
        var a = NewLog("a2", "srv1-aaaaaaaaaaaaaaaaaaaa");
        var b = NewLog("b2", "srv1-bbbbbbbbbbbbbbbbbbbb");
        var added = a.Add(BanLog.ScopeMaster, BanLog.KindIpBan, "198.51.100.20", "Abuse", null);
        var wire = a.ExportOwn().Single();
        Assert.True(b.Merge(wire));
        var forged = new BanRecord
        {
            Id = wire.Id, Issuer = wire.Issuer, Seq = wire.Seq + 5, Scope = BanLog.ScopeMaster, Kind = wire.Kind,
            Hashes = wire.Hashes, Reason = wire.Reason, Revoked = true, Updated = wire.Updated,
        };
        Assert.False(b.AcceptFromPeer(b.Issuer, forged, relayed: false));
        Assert.True(b.AcceptFromPeer(a.Issuer, forged, relayed: false));

        var lift = b.Remove(wire.Issuer, wire.Id);
        Assert.True(lift.Ok, lift.Error);
        Assert.Equal(BanLog.KindLift, lift.Row!.Kind);
        Assert.True(a.AcceptFromPeer(b.Issuer, b.ExportOwn().Single(r => r.Kind == BanLog.KindLift), relayed: false));
        Assert.True(a.Merge(b.ExportOwn().Single(r => r.Kind == BanLog.KindLift)));
        Assert.Null(a.Hit(a.Clock(), new[] { ("ip", "198.51.100.20") }));
        Assert.Null(b.Hit(b.Clock(), new[] { ("ip", "198.51.100.20") }));
    }

    [Fact]
    public void MasterIssuedRow_IsRelayedByAPeer()
    {
        var master = NewLog("m", "mst-0011223344556677");
        master.EnableSigning();
        var peer = NewLog("p", "srv1-cccccccccccccccccccc");
        var other = NewLog("o", "srv1-dddddddddddddddddddd");
        Assert.True(master.Add(BanLog.ScopeMaster, BanLog.KindCardTimeout, "TESTCARD09", "Leaving matches", master.Clock().AddMinutes(30)).Ok);
        var row = master.ExportOwn().Single();
        Assert.True(peer.Merge(row));
        var relayed = peer.ExportRelayedMasters().Single();
        Assert.False(other.AcceptFromPeer(peer.Issuer, relayed, relayed: true));   // master key not pinned yet
        Assert.True(other.TrustMaster(master.Issuer, master.SigningKey));
        Assert.True(other.AcceptFromPeer(peer.Issuer, relayed, relayed: true));
        Assert.False(other.AcceptFromPeer(peer.Issuer, relayed, relayed: false));
        Assert.True(other.Merge(relayed));
        var hit = other.Hit(other.Clock(), new[] { ("card", "TESTCARD09") });
        Assert.Equal("master_card_timeout", hit!.Error);
        Assert.Contains("2026-12-16 12:30 UTC", hit.Message, StringComparison.Ordinal);
        Assert.Contains("Leaving matches", hit.Message, StringComparison.Ordinal);

        Assert.True(master.Remove(row.Issuer, row.Id).Ok);
        Assert.True(peer.Merge(master.ExportOwn().Single()));
        Assert.True(other.AcceptFromPeer(peer.Issuer, peer.ExportRelayedMasters().Single(), relayed: true));
        Assert.True(other.Merge(peer.ExportRelayedMasters().Single()));
        Assert.Null(other.Hit(other.Clock(), new[] { ("card", "TESTCARD09") }));
    }

    [Fact]
    public void OlderSequenceDoesNotReviveARemovedBan()
    {
        var a = NewLog("old", "srv1-eeeeeeeeeeeeeeeeeeee");
        var b = NewLog("oldb", "srv1-ffffffffffffffff0000");
        a.Add(BanLog.ScopeMaster, BanLog.KindCardBan, "TESTCARD01", "Cheating", null);
        var first = a.ExportOwn().Single();
        Assert.True(b.Merge(first));
        a.Remove(first.Issuer, first.Id);
        var revoked = a.ExportOwn().Single();
        Assert.True(b.Merge(revoked));
        Assert.False(b.Merge(first));
        Assert.Null(b.Hit(b.Clock(), new[] { ("card", "TESTCARD01") }));
    }

    private static BanRecord PeerRow(int i, string issuer, DateTimeOffset now, DateTimeOffset? until = null, bool revoked = false) => new()
    {
        Id = i.ToString("x16"), Issuer = issuer, Seq = 1, Scope = BanLog.ScopeMaster,
        Kind = until is null ? BanLog.KindCardBan : BanLog.KindCardTimeout,
        Hashes = { BanLog.Hash("card", "card" + i) }, Reason = "spam", Until = until, Revoked = revoked, Updated = now,
    };

    // Review finding 6
    [Fact]
    public void ReviewMaster_expired_and_revoked_peer_rows_fill_the_log_forever_and_block_local_bans()
    {
        var now = DateTimeOffset.UtcNow;
        var server = NewLog("server-full", "srv1-server00000000000000");
        server.Clock = () => now;
        // one peer (or the master's GET /bans, merged without any issuer filter) sends 2000 short timeouts that already ended
        for (var i = 0; i < BanLog.MaxRecords; i++)
            server.Merge(PeerRow(i, "srv1-peer00000000000000000", now, until: now.AddMinutes(-1)));
        Assert.Null(server.Hit(now, new[] { ("card", "card5") }));   // none of them is in effect

        var (ok, error, _) = server.Add(BanLog.ScopeLocal, BanLog.KindCardBan, "9999888877776666", "cheater", null);
        Assert.True(ok, error);
    }

    [Fact]
    public void ActivePeerRows_CannotFillTheSpaceForThisServersOwnBans()
    {
        var log = NewLog("quota", "srv1-server00000000000000");
        var now = log.Clock();
        var rows = Enumerable.Range(0, BanLog.MaxRecords).Select(i => PeerRow(i, "srv1-peer00000000000000000", now)).ToList();
        Assert.Equal(BanLog.MaxPerIssuer, log.MergeAll(rows));   // one issuer can hold at most its quota
        Assert.Equal(BanLog.MaxRecords - BanLog.MaxPerIssuer,
            log.MergeAll(Enumerable.Range(0, BanLog.MaxRecords).Select(i => PeerRow(i, "srv1-other0000000000000000", now))));
        Assert.False(log.Merge(PeerRow(1, "srv1-third0000000000000000", now)));   // learned rows are full ...
        var own = log.Add(BanLog.ScopeMaster, BanLog.KindCardBan, "TESTCARD01", "Cheating", null);   // ... own bans still fit
        Assert.True(own.Ok, own.Error);
        Assert.True(log.Add(BanLog.ScopeLocal, BanLog.KindIpBan, "203.0.113.10", "Abuse", null).Ok);

        var reloaded = BanLog.Load(Path.Combine(_dir, "quota.json"), null);
        Assert.Equal(BanLog.MaxRecords + 2, reloaded.Snapshot().Count);
    }

    [Fact]
    public void RevokedRowsAndStaleLifts_ArePrunedAfterTheRetention_ButKeptUntilThen()
    {
        var log = NewLog("prune", "srv1-server00000000000000");
        var t0 = log.Clock();
        var row = PeerRow(1, "srv1-peer00000000000000000", t0);
        Assert.True(log.Merge(row));
        var lift = log.Remove(row.Issuer, row.Id).Row!;
        var revoked = PeerRow(1, "srv1-peer00000000000000000", t0);
        revoked.Seq = 2;
        revoked.Revoked = true;
        Assert.True(log.Merge(revoked));

        log.Clock = () => t0 + BanLog.EndedRetention - TimeSpan.FromHours(1);
        Assert.Equal(0, log.MergeAll(Array.Empty<BanRecord>()));
        Assert.False(log.Merge(PeerRow(1, "srv1-peer00000000000000000", t0)));   // tombstone still blocks the older copy
        Assert.Equal(2, log.Snapshot().Count);

        log.Clock = () => t0 + BanLog.EndedRetention + TimeSpan.FromHours(1);
        log.MergeAll(Array.Empty<BanRecord>());
        Assert.DoesNotContain(log.Snapshot(), r => r.Id == lift.Id || r.Id == row.Id);
    }

    // Review finding 7
    [Fact]
    public void ReviewMaster_any_federation_peer_can_forge_a_master_issued_row_and_lift_a_master_ban()
    {
        var now = DateTimeOffset.UtcNow;
        var master = NewLog("master-signs", "mst-0000000000000000");
        master.EnableSigning();
        var server = NewLog("server-pins", "srv1-server00000000000000");
        Assert.True(server.TrustMaster(master.Issuer, master.SigningKey));   // learned from the master's own GET /bans
        var (ok, _, _) = master.Add(BanLog.ScopeMaster, BanLog.KindCardBan, "1234567890123456", "cheating", null);
        Assert.True(ok);
        var genuine = master.ExportOwn().Single();
        Assert.True(server.AcceptFromPeer("srv1-anypeer0000000000000", genuine, relayed: true));
        Assert.True(server.Merge(genuine));
        Assert.NotNull(server.Hit(now, new[] { ("card", "1234567890123456") }));

        // a federation peer (not a master) "relays" a row under the master's issuer with a higher seq
        var forged = new BanRecord
        {
            Id = genuine.Id, Issuer = genuine.Issuer, Seq = long.MaxValue / 2, Scope = "master", Kind = BanLog.KindCardBan,
            Hashes = genuine.Hashes.ToList(), Reason = "x", Revoked = true, Updated = now, Sig = genuine.Sig,
        };
        var accepted = server.AcceptFromPeer("srv1-evilpeer000000000000", forged, relayed: true) && server.Merge(forged);
        Assert.False(server.Merge(master.ExportOwn().Single()));   // already has the master's real row
        Assert.False(accepted);
        Assert.NotNull(server.Hit(now, new[] { ("card", "1234567890123456") }));

        // a different (self-made) "master" key can't be used for that issuer, and an unsigned row is never relayed
        var impostor = NewLog("impostor", "mst-0000000000000000");
        impostor.EnableSigning();
        Assert.True(impostor.Add(BanLog.ScopeMaster, BanLog.KindCardBan, "1234567890123456", "x", null).Ok);
        Assert.False(server.AcceptFromPeer("srv1-evilpeer000000000000", impostor.ExportOwn().Single(), relayed: true));
        forged.Sig = null;
        Assert.False(server.AcceptFromPeer("srv1-evilpeer000000000000", forged, relayed: true));
    }

    [Fact]
    public void SignedMasterRow_StillVerifies_AfterTheWireJsonRoundTrip_AndTheKeySurvivesARestart()
    {
        var path = Path.Combine(_dir, "master-restart.json");
        var master = BanLog.Load(path, "mst-0011223344556677");
        var key = master.EnableSigning();
        Assert.True(master.Add(BanLog.ScopeMaster, BanLog.KindCardTimeout, "TESTCARD09", "Leaving", DateTimeOffset.UtcNow.AddMinutes(17.123)).Ok);
        Assert.Equal(key, BanLog.Load(path, null).EnableSigning());

        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var wire = System.Text.Json.JsonSerializer.Deserialize<BanRecord>(System.Text.Json.JsonSerializer.Serialize(master.ExportOwn().Single(), web), web)!;
        var server = BanLog.Load(Path.Combine(_dir, "server-restart.json"), "srv1-server00000000000000");
        Assert.True(server.TrustMaster(master.Issuer, key));
        var reloaded = BanLog.Load(Path.Combine(_dir, "server-restart.json"), null);   // the pin is kept on disk
        Assert.True(reloaded.AcceptFromPeer("srv1-peer00000000000000000", wire, relayed: true));
    }
}
