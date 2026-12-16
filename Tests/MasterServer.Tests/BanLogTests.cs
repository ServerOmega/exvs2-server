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
        Assert.True(BanLog.AcceptFromPeer(a.Issuer, wire, relayed: false));
        Assert.False(BanLog.AcceptFromPeer(b.Issuer, wire, relayed: false));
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
        Assert.False(BanLog.AcceptFromPeer(b.Issuer, forged, relayed: false));
        Assert.True(BanLog.AcceptFromPeer(a.Issuer, forged, relayed: false));

        var lift = b.Remove(wire.Issuer, wire.Id);
        Assert.True(lift.Ok, lift.Error);
        Assert.Equal(BanLog.KindLift, lift.Row!.Kind);
        Assert.True(BanLog.AcceptFromPeer(b.Issuer, b.ExportOwn().Single(r => r.Kind == BanLog.KindLift), relayed: false));
        Assert.True(a.Merge(b.ExportOwn().Single(r => r.Kind == BanLog.KindLift)));
        Assert.Null(a.Hit(a.Clock(), new[] { ("ip", "198.51.100.20") }));
        Assert.Null(b.Hit(b.Clock(), new[] { ("ip", "198.51.100.20") }));
    }

    [Fact]
    public void MasterIssuedRow_IsRelayedByAPeer()
    {
        var master = NewLog("m", "mst-0011223344556677");
        var peer = NewLog("p", "srv1-cccccccccccccccccccc");
        var other = NewLog("o", "srv1-dddddddddddddddddddd");
        Assert.True(master.Add(BanLog.ScopeMaster, BanLog.KindCardTimeout, "TESTCARD09", "Leaving matches", master.Clock().AddMinutes(30)).Ok);
        var row = master.ExportOwn().Single();
        Assert.True(peer.Merge(row));
        var relayed = peer.ExportRelayedMasters().Single();
        Assert.True(BanLog.AcceptFromPeer(peer.Issuer, relayed, relayed: true));
        Assert.False(BanLog.AcceptFromPeer(peer.Issuer, relayed, relayed: false));
        Assert.True(other.Merge(relayed));
        var hit = other.Hit(other.Clock(), new[] { ("card", "TESTCARD09") });
        Assert.Equal("master_card_timeout", hit!.Error);
        Assert.Contains("2026-12-16 12:30 UTC", hit.Message, StringComparison.Ordinal);
        Assert.Contains("Leaving matches", hit.Message, StringComparison.Ordinal);

        Assert.True(master.Remove(row.Issuer, row.Id).Ok);
        Assert.True(peer.Merge(master.ExportOwn().Single()));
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
}
