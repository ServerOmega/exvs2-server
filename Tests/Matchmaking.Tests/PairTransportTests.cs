using System.Globalization;
using System.Net;
using System.Text.Json;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using ServerInfinite.RelayFallback;
using Xunit;

namespace Matchmaking.Tests;

public sealed class PairTransportTests
{
    private sealed class Scenario
    {
        public double Now = 100;
        public long Unix => 1_800_000_000 + (long)Math.Floor(Now);
        public Matchmaker Mm { get; }
        public RelayHub Hub { get; }
        public Matchmaker.Room Room { get; }
        public string Original { get; }
        public List<string> Log { get; } = new();
        public HashSet<uint> CardsOut { get; } = new();

        public Scenario(bool enabled = true, int sessionSeconds = 1800)
        {
            Hub = new RelayHub(Enumerable.Range(1, 32).Select(n => (byte)n).ToArray(),
                new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093), () => Unix)
            {
                ForwardData = false, PunchEnabled = true, Ipv6Signal = true, SessionMaxSeconds = sessionSeconds,
            };
            Mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
            {
                Relay = Hub, PairTransportEnabled = enabled, PairTransportUnixNow = () => Unix,
                CardIn = (p, _) => !CardsOut.Contains(p), StaleAfter = 1000, PairPracticeSearch = true,
                PairNeverCpu = true, NoCpuPartner = true, CpuPartnerCancelSeconds = 5, Log = Log.Add,
            };
            Mm.RegisterIssued(new uint[] { 10, 11 }, "203.0.113.10", Now);
            Mm.RegisterIssued(new uint[] { 20, 21 }, "203.0.113.20", Now);
            Assert.Equal(ErrorCode.Success, Mm.Entry(Entry(10, world: 5), Now));
            Assert.Equal(ErrorCode.Success, Mm.Entry(Entry(20, world: 5), Now));
            Room = Assert.IsType<Matchmaker.Room>(Mm.Check(10, Now).Room);
            Assert.NotNull(Mm.Check(20, Now).Room);
            Original = Mm.RelayGrantFor(110, Now)!.Grant;
        }

        public void Queue(double at = 123.664)
        {
            Now = at;
            Assert.Equal(ErrorCode.Success, Mm.Entry(Entry(10, 20, apply: 2), Now));
            Assert.Null(Mm.Check(10, Now).Room);
        }

        public PairTransportView? Lease(uint pilot = 110) => Mm.PairTransportFor(pilot, Now);
    }

    private static Client Cab(uint n) => new()
    {
        NodeId = n, PcbSerial = $"synthetic-{n}", GlobalIpaddress = $"203.0.113.{n}", GlobalPort = 48001,
        LocalIpaddress = $"192.168.1.{n}", LocalPort = 48001, LocId = "synthetic",
        Properties = { new Client.Property { PropertyId = 0, PropertyValue = "Y" } },
    };

    private static Request.EntryMatching Entry(uint node, uint partner = 0, uint apply = 1, uint world = 23)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cab(node), Myplayer = new Player { BanapassportAmId = node + 100 },
            World = new World { MuchaGameId = "synthetic", Version = 1, WorldId = world }, MatchingTimeout = 300,
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = world == 5 ? 110 : 0 });
        if (partner != 0)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cab(partner), Player = new Player { BanapassportAmId = partner + 100 } });
        return e;
    }

    private static long Expiry(string grant) => long.Parse(grant.Split('\n')
        .Single(l => l.StartsWith("expires=", StringComparison.Ordinal)).AsSpan(8), CultureInfo.InvariantCulture);

    private static string Identity(string grant) => string.Join('\n', grant.Split('\n').Where(l => !l.StartsWith("expires=", StringComparison.Ordinal)));

    [Fact]
    public void Tokyo5053_IntactQueueKeepsTransport_GraceCancelDoesNotRevoke_CpuReplacementDoes()
    {
        var s = new Scenario();
        s.Queue();
        Assert.Null(s.Mm.CurrentRoomOf(110, s.Now));
        Assert.Null(s.Mm.RelayGrantFor(110, s.Now));
        var lease = Assert.IsType<PairTransportView>(s.Lease());
        var other = Assert.IsType<PairTransportView>(s.Lease(120));
        Assert.Equal(s.Room.RoomId, lease.RoomId);
        Assert.Equal(Identity(s.Original), Identity(lease.Relay.Grant));
        Assert.Equal(s.Unix + Matchmaker.PairTransportRenewSeconds, Expiry(lease.Relay.Grant));
        Assert.Equal(Expiry(lease.Relay.Grant) * 1000, lease.ExpiresAtUnixMs);
        Assert.Equal(lease.LeaseId, other.LeaseId);
        Assert.Equal(lease.PartnerPk, other.SelfPk);
        Assert.Equal(lease.SelfPk, other.PartnerPk);
        Assert.Equal(Matchmaker.SeatSerialKey(s.Room.RoomId, "synthetic-10"), lease.SelfSk);
        var json = JsonSerializer.SerializeToElement(lease);
        Assert.Equal(1, json.GetProperty("v").GetInt32());
        Assert.Equal("queued", json.GetProperty("state").GetString());
        Assert.Equal(lease.SelfSk, json.GetProperty("relay").GetProperty("sk").GetString());

        s.Now = 132.315; // 8.651s after the intact duo entry, like Tokyo's first ignored cancel.
        s.Mm.Cancel(10, s.Now, applyId: 2);
        Assert.Contains(s.Log, l => l.Contains("ignored-cancel-grace"));
        Assert.Equal(lease.LeaseId, s.Lease()!.LeaseId);
        Assert.True(s.Lease()!.ExpiresAtUnixMs > lease.ExpiresAtUnixMs);

        s.Now = 146.829;
        var cpu = Entry(20, 21, apply: 3);
        cpu.Groups[0].Client.Properties[0].PropertyValue = "N";
        s.Mm.Entry(cpu, s.Now);
        Assert.Null(s.Lease());
        Assert.Null(s.Lease(120));
        s.Now += 6.223;
        Assert.Equal(ErrorCode.MatchCanceled, s.Mm.Check(20, s.Now).Code);
        Assert.Contains(s.Log, l => l.Contains("cpu-partner-timeout"));
    }

    [Fact]
    public void LeaseLastsAsLongAsTheQueuedSearchWithNoFixedCeiling()
    {
        var s = new Scenario();
        s.Queue(120);
        var first = s.Lease()!;
        for (var now = 125; now < 400; now += 5)   // well past the old 120 s cap; the search itself times out at 420
        {
            s.Now = now;
            s.Mm.Entry(Entry(10, 20, apply: 2), s.Now);
            var lease = Assert.IsType<PairTransportView>(s.Lease());
            Assert.Equal(first.LeaseId, lease.LeaseId);
            Assert.InRange(lease.ExpiresAtUnixMs, s.Unix * 1000 + 1, (s.Unix + Matchmaker.PairTransportRenewSeconds) * 1000);
        }
        s.Now = 421;
        Assert.Null(s.Lease());
        Assert.Null(s.Lease(120));
    }

    [Fact]
    public void MissedChecksDoNotEndTheLeaseWhileTheSameSearchContinues()
    {
        var s = new Scenario();
        s.Queue(120);
        var first = s.Lease()!;
        s.Now = 120 + Matchmaker.PairTransportRenewSeconds + 15;   // the Client missed several checks and its short lease ran out
        var later = Assert.IsType<PairTransportView>(s.Lease());
        Assert.Equal(first.LeaseId, later.LeaseId);
        Assert.Equal(first.LeaseId, s.Lease(120)!.LeaseId);
    }

    [Fact]
    public void CancelGraceResumeKeepsTheLeaseForTheResumedSearch()
    {
        var s = new Scenario();
        s.Queue();
        var lease = s.Lease()!;
        s.Now += 3;
        s.Mm.Cancel(10, s.Now, applyId: 2);   // swallowed: Team Up cancel grace
        Assert.Contains(s.Log, l => l.Contains("ignored-cancel-grace"));
        s.Now += 1;
        Assert.Equal(ErrorCode.Success, s.Mm.Entry(Entry(10, 20, apply: 3), s.Now));
        Assert.Equal(lease.LeaseId, s.Lease()!.LeaseId);
        Assert.Equal(lease.LeaseId, s.Lease(120)!.LeaseId);
    }

    [Theory]
    [InlineData("solo")]
    [InlineData("partner")]
    [InlineData("source")]
    [InlineData("pilot")]
    [InlineData("node")]
    public void ReplacementOrMergedIdentityChangeRevokesBothSeats(string change)
    {
        var s = new Scenario();
        s.Queue();
        Assert.NotNull(s.Lease());
        var entry = Entry(10, change == "solo" ? 0u : change == "partner" ? 30u : 20u, apply: 2);
        if (change == "source") entry.Groups[0].Client.GlobalIpaddress = "198.51.100.80";
        if (change == "pilot") entry.Groups[0].Player.BanapassportAmId = 999;
        if (change == "node") entry.Groups[0].Client.NodeId = 40;
        s.Now++;
        s.Mm.Entry(entry, s.Now);
        Assert.Null(s.Lease());
        Assert.Null(s.Lease(120));
    }

    [Fact]
    public void RejectedCabinetImpersonationCannotRevokeAnOtherwiseIntactPair()
    {
        var s = new Scenario();
        s.Queue();
        var lease = s.Lease()!;
        var forged = Entry(10, 20, apply: 2);
        forged.Groups[0].Client.PcbSerial = "different-cabinet";
        Assert.Equal(ErrorCode.ErrDuplicateEntry, s.Mm.Entry(forged, s.Now + 1));
        Assert.Equal(lease.LeaseId, s.Lease()!.LeaseId);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("card-out")]
    [InlineData("presence-unknown")]
    [InlineData("registration")]
    [InlineData("hub-off")]
    [InlineData("signaling-off")]
    [InlineData("feature-off")]
    [InlineData("stale")]
    [InlineData("gate")]
    [InlineData("dead-report")]
    [InlineData("presence-error")]
    public void RevocationIsFailClosedAndCannotBeRenewed(string reason)
    {
        var s = new Scenario();
        s.Queue();
        Assert.NotNull(s.Lease());
        s.Now++;
        switch (reason)
        {
            case "cancel": s.Mm.TeamUpCancelGraceSeconds = 0; s.Mm.Cancel(10, s.Now, applyId: 2); break;
            case "card-out": s.CardsOut.Add(120); break;
            case "presence-unknown": s.Mm.CardIn = (_, _) => null; break;
            case "registration": s.Mm.RegisterIssued(new uint[] { 40, 41 }, "203.0.113.20", s.Now); break;
            case "hub-off": s.Mm.Relay = null; break;
            case "signaling-off": s.Mm.Relay = new RelayHub(new byte[32], new IPEndPoint(IPAddress.Loopback, 28093)) { Ipv6Signal = false, PunchEnabled = false }; break;
            case "feature-off": s.Mm.PairTransportEnabled = false; break;
            case "stale": s.Mm.StaleAfter = 0.1; break;
            case "gate": s.Mm.NetcodeStatusOf = _ => new NetcodeStatus { ExeOk = false }; break;
            case "dead-report":
                s.Mm.DeadSeatReports = true;
                s.Mm.ReportDeadSeats(new RelayDeadReport(s.Room.RoomId, 0, new[] { (1, 1) }, 5), s.Now);
                break;
            case "presence-error": s.Mm.CardIn = (_, _) => throw new InvalidOperationException("synthetic"); break;
        }
        Assert.Null(s.Lease());
        Assert.Null(s.Lease(120));
        s.CardsOut.Clear();
        s.Mm.CardIn = (_, _) => true;
        s.Mm.PairTransportEnabled = true;
        s.Mm.Relay = s.Hub;
        Assert.Null(s.Lease());
    }

    [Fact]
    public void BattleGrantSupersedesAndCannotResurrectPracticeLease()
    {
        var s = new Scenario();
        s.Queue();
        Assert.NotNull(s.Lease());
        s.Now += 40;
        s.Mm.Entry(Entry(30, 40), s.Now);
        var room = Assert.IsType<Matchmaker.Room>(s.Mm.Check(10, s.Now).Room);
        Assert.Equal(4, room.Humans);
        Assert.Null(s.Lease());
        Assert.NotEqual(s.Room.RoomId, s.Mm.RelayGrantFor(110, s.Now)!.RoomId);
        s.Mm.Entry(Entry(10, 20, apply: 3), s.Now + 70);
        Assert.Null(s.Lease());
    }

    [Fact]
    public void OriginalHubExpiryIsNeverExtendedAndUnrelatedPilotGetsNothing()
    {
        var s = new Scenario(sessionSeconds: 30);
        s.Queue(125);
        Assert.Equal(Expiry(s.Original), Expiry(s.Lease()!.Relay.Grant));
        Assert.Null(s.Lease(999));
        s.Now = 130;
        Assert.Null(s.Lease());
        Assert.Equal(s.Original, s.Hub.GrantText(s.Room.RoomId, 10, 125));
    }

    [Fact]
    public void DefaultOffAndDirectTeamWithoutPracticeRoomDoNotAuthorize()
    {
        Assert.False(new Matchmaker().PairTransportEnabled);
        var s = new Scenario(enabled: false);
        s.Queue();
        Assert.Null(s.Lease());
        s.Mm.PairTransportEnabled = true;
        Assert.Null(s.Lease());
        var mm = new Matchmaker(allowPartial: false) { Relay = s.Hub, PairTransportEnabled = true, CardIn = (_, _) => true };
        mm.Entry(Entry(30, 40), 100);
        Assert.Null(mm.PairTransportFor(130, 100));
    }

    [Theory]
    [InlineData("canceled-room")]
    [InlineData("changed-source")]
    [InlineData("changed-serial")]
    [InlineData("no-presence")]
    [InlineData("signaling-disabled")]
    [InlineData("registered-again")]
    public void HandoffRequiresLiveOriginalPairAndCabinets(string change)
    {
        var s = new Scenario();
        var incoming = Entry(10, 20, apply: 2);
        switch (change)
        {
            case "canceled-room": s.Mm.Cancel(10, 101); break;
            case "changed-source": incoming.Groups[0].Client.GlobalIpaddress = "198.51.100.40"; break;
            case "changed-serial": incoming.Groups[0].Client.PcbSerial = "new-cabinet"; break;
            case "no-presence": s.Mm.CardIn = null; break;
            case "registered-again": s.Mm.RegisterIssued(new uint[] { 40, 41 }, "203.0.113.20", 101); break;
            case "signaling-disabled":
                s.Mm.Relay = new RelayHub(new byte[32], new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093))
                    { Ipv6Signal = false, PunchEnabled = false };
                break;
        }
        s.Now = 123;
        s.Mm.Entry(incoming, s.Now);
        Assert.Null(s.Lease());
    }

    [Fact]
    public void LeaseNeverOutlivesTheOriginalRelayAuthorizationAndHubExpiryCannotBeLocallyExtended()
    {
        var s = new Scenario(sessionSeconds: 141);   // the room's relay authorization ends 141 s after it was granted at 100
        s.Queue(120.9);
        s.Now = 240.8;
        var last = Assert.IsType<PairTransportView>(s.Lease());
        Assert.Equal(Expiry(s.Original), Expiry(last.Relay.Grant));
        var extended = s.Hub.GrantText(s.Room.RoomId, 10, s.Now, long.MaxValue - 1)!;
        Assert.Equal(Expiry(s.Original), Expiry(extended));
        Assert.Equal(Identity(s.Original), Identity(extended));
        s.Now = 241;
        Assert.Null(s.Lease());   // no whole second left on the original authorization
        Assert.Null(s.Hub.GrantText(s.Room.RoomId, 10, s.Now, s.Unix));
        s.Mm.Entry(Entry(10, 20, apply: 2), s.Now);
        Assert.Null(s.Lease());
    }
}
