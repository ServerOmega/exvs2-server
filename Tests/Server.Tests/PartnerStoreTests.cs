using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Controllers;
using ServerInfinite.Matchmaking;
using System.Net;
using System.Security.Cryptography;
using ServerInfinite.HubPass;
using ServerInfinite.Models.Config;
using ServerInfinite.PartnerStore;
using ServerInfinite.RelayFallback;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-12-16 partner store] Two players at different homes paired into a store of their own.</summary>
public sealed class PartnerStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("partner-store-").FullName;
    private DateTimeOffset _clock = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private double _now = 1000;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private RelayHub Hub(bool forward = false) => new(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray(), new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093), () => _clock.ToUnixTimeSeconds())
    { ForwardData = forward, PunchEnabled = true };

    private PartnerStoreService Svc(RelayHub? hub, Action<PartnerStoreConfigurations>? edit = null)
    {
        var c = new PartnerStoreConfigurations { Enabled = true, HubHost = "hub.example", HubPort = 28100 };
        edit?.Invoke(c);
        return new PartnerStoreService(c, () => hub, () => _now, () => _clock.ToUnixTimeSeconds());
    }

    private static uint Cab(byte last, int seat) => (uint)last << 24 | 0x026400u | (uint)(0x40 + seat);
    private const string PassA = "AAAAAAAAAAAAAAAAAAAAAA", PassB = "BBBBBBBBBBBBBBBBBBBBBB", PassC = "CCCCCCCCCCCCCCCCCCCCCC";

    [Fact]
    public void BothAskForEachOther_Paired_WithASignalOnlyGrantNamingThePartnersStandInAddress()
    {
        var hub = Hub();
        var s = Svc(hub);
        Assert.Equal("waiting", s.Request(10, 20, Cab(21, 1), 1, PassA).State);
        _now += 2;
        var b = s.Request(20, 10, Cab(21, 2), 2, PassB);
        Assert.Equal("paired", b.State);
        var a = s.Request(10, 20, Cab(21, 1), 1, PassA);
        Assert.Equal("paired", a.State);
        Assert.Equal(a.Store, b.Store);
        Assert.Equal(a.RoomId, b.RoomId);
        Assert.True(a.RoomId >= PartnerStoreService.FirstRoomId);
        Assert.Matches("^[0-9a-f]{32}$", a.Store);
        Assert.Equal("pair-" + a.Store, a.Lm);
        Assert.Equal((1, 2), (a.Seat, b.Seat));
        Assert.Equal(Cab(21, 2), a.PartnerCabId);
        Assert.Equal("hub.example", a.HubHost);
        // A's hook: slot 0, punch first to slot 1, and slot 1 is the address A's game is told for B.
        Assert.Contains("slot=0\n", a.Grant);
        Assert.Contains("first=1\n", a.Grant);
        Assert.Contains($"peer=1,{Cab(21, 2)},198.18.2.21:48002\n", a.Grant);
        Assert.Contains($"peer=0,{Cab(21, 1)},198.18.1.21:48001\n", b.Grant);
        Assert.Equal(a.Store, s.StoreFor(PassA));
        Assert.Equal(a.Store, s.StoreFor(PassB));
        Assert.Null(s.StoreFor(PassC));
        Assert.Equal(1, s.PairCount);
    }

    [Fact]
    public void SameSeat_TheSecondToAskMoves()
    {
        var s = Svc(Hub());
        s.Request(10, 20, Cab(30, 1), 1, PassA);
        _now += 1;
        var b = s.Request(20, 10, Cab(40, 1), 1, PassB);
        Assert.Equal(1, b.PartnerSeat);
        Assert.Equal(2, b.Seat);
        Assert.Equal(Cab(40, 2), b.CabId);
        Assert.Contains($"peer=0,{Cab(30, 1)},198.18.1.30:48001", b.Grant);
    }

    [Fact]
    public void FindAPartner_FirstComeFirstServed_InvitesAreNotTaken()
    {
        var s = Svc(Hub());
        Assert.Equal("waiting", s.Request(30, 99, Cab(5, 1), 1, PassC).State);   // asked for someone else by name
        _now += 1;
        Assert.Equal("waiting", s.Request(10, 0, Cab(6, 1), 1, PassA).State);
        _now += 1;
        var b = s.Request(20, 0, Cab(7, 2), 2, PassB);
        Assert.Equal("paired", b.State);
        Assert.Equal(10u, b.PartnerPilotId);
    }

    [Fact]
    public void AsksRunOut_PairsRunOut_AndCancelEndsBoth()
    {
        var s = Svc(Hub(), c => { c.AskSeconds = 10; c.PairMinutes = 5; });
        s.Request(10, 20, Cab(21, 1), 1, PassA);
        _now += 11;
        Assert.Equal("waiting", s.Request(20, 10, Cab(22, 2), 2, PassB).State); // A's ask was gone
        Assert.Equal("paired", s.Request(10, 20, Cab(21, 1), 1, PassA).State);
        Assert.True(s.Cancel(20));
        Assert.Null(s.StoreFor(PassA));
        Assert.Equal("waiting", s.Request(10, 20, Cab(21, 1), 1, PassA).State);
        Assert.Equal("paired", s.Request(20, 10, Cab(22, 2), 2, PassB).State);
        _clock = _clock.AddMinutes(6);
        Assert.Null(s.StoreFor(PassA));
    }

    [Theory]
    [InlineData(10u, 10u, 0x15026441u, 1, 400)]   // yourself
    [InlineData(10u, 20u, 0x15026442u, 1, 400)]   // id and seat disagree
    [InlineData(10u, 20u, 0x00026441u, 1, 400)]   // no address byte
    [InlineData(10u, 20u, 0x15026445u, 5, 400)]   // seat 5
    public void BadAsks_SayWhy(uint me, uint partner, uint cab, int seat, int status)
    {
        var a = Svc(Hub()).Request(me, partner, cab, seat, PassA);
        Assert.Equal(status, a.Status);
        Assert.False(string.IsNullOrEmpty(a.Error));
    }

    [Fact]
    public void Off_OrNoRelay_IsRefused()
    {
        Assert.Equal(404, Svc(Hub(), c => c.Enabled = false).Request(10, 20, Cab(21, 1), 1, PassA).Status);
        Assert.Equal(503, Svc(null).Request(10, 20, Cab(21, 1), 1, PassA).Status);
    }

    [Fact]
    public void SignalOnlySession_NeverForwardsGameData_EvenWithForwardDataOn()
    {
        var hub = Hub(forward: true);
        var members = new[]
        {
            new RelayMember(0, 1, "198.18.1.21", 48001, "", 0, false, true),
            new RelayMember(1, 2, "198.18.2.22", 48002, "", 0, false, true),
        };
        Assert.True(hub.EnsureHostedSignalOnly(0xFE000001, members, _now, 3600));
        Assert.False(hub.EnsureHostedSignalOnly(0xFE000001, members, _now, 3600)); // the room id is taken
        Assert.Contains("first=1", hub.GrantText(0xFE000001, 1, _now));
        var g1 = Parse(hub.GrantText(0xFE000001, 1, _now)!);
        var g2 = Parse(hub.GrantText(0xFE000001, 2, _now)!);
        var a = new IPEndPoint(IPAddress.Parse("203.0.113.5"), 50001);
        var b = new IPEndPoint(IPAddress.Parse("203.0.113.6"), 50002);
        // both say hello (registered), then A sends B game data: dropped, nothing goes to B
        hub.Handle(RelayWire.Build(RelayWire.Hello, 0, RelayWire.CtrlSlot, g1.Session, 1, default, g1.Key), a, _now);
        hub.Handle(RelayWire.Build(RelayWire.Hello, 1, RelayWire.CtrlSlot, g2.Session, 1, default, g2.Key), b, _now);
        var before = hub.Forwarded;
        var sent = hub.Handle(RelayWire.Build(RelayWire.Data, 0, 1, g1.Session, 2, new byte[] { 0xc4, 1 }, g1.Key), a, _now + 0.1);
        Assert.DoesNotContain(sent, o => o.To.Equals(b));
        Assert.Equal(before, hub.Forwarded);
        // the same with a normal session on this hub: forwarded (so the test above really saw the signal-only rule)
        Assert.True(hub.EnsureHosted(77, members, _now));
        var n1 = Parse(hub.GrantText(77, 1, _now)!); var n2 = Parse(hub.GrantText(77, 2, _now)!);
        var c = new IPEndPoint(IPAddress.Parse("203.0.113.7"), 50003); var d = new IPEndPoint(IPAddress.Parse("203.0.113.8"), 50004);
        hub.Handle(RelayWire.Build(RelayWire.Hello, 0, RelayWire.CtrlSlot, n1.Session, 1, default, n1.Key), c, _now);
        hub.Handle(RelayWire.Build(RelayWire.Hello, 1, RelayWire.CtrlSlot, n2.Session, 1, default, n2.Key), d, _now);
        Assert.Contains(hub.Handle(RelayWire.Build(RelayWire.Data, 0, 1, n1.Session, 2, new byte[] { 0xc4, 1 }, n1.Key), c, _now + 0.1), o => o.To.Equals(d));
    }

    private static (ulong Session, int Slot, byte[] Key) Parse(string grant)
    {
        var d = grant.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('=', 2)).Where(p => p.Length == 2).GroupBy(p => p[0]).ToDictionary(g => g.Key, g => g.First()[1]);
        return (Convert.ToUInt64(d["session"], 16), int.Parse(d["slot"]), Convert.FromHexString(d["key"]));
    }

    [Fact]
    public void HubPass_NamesTheStore_WhilePaired()
    {
        var pass = new HubPassService(new HubPassConfigurations { Enabled = true }, _dir, null, () => _clock);
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var spki = card.ExportSubjectPublicKeyInfo();
        var id = HubPassCrypto.PassId(spki);
        const string store = "0123456789abcdef0123456789abcdef";
        pass.StoreFor = p => p == id ? store : null;
        var r = pass.Issue(Req(card, _clock), "198.51.100.7");
        using var pub = HubPassCrypto.ImportPublic(pass.PublicKey)!;
        Assert.Equal(store, HubPassCrypto.VerifyPass(r.Pass!, pub, _clock)!.Store);
        pass.StoreFor = _ => null;
        var plain = pass.Issue(Req(card, _clock), "198.51.100.7");
        Assert.Null(HubPassCrypto.VerifyPass(plain.Pass!, pub, _clock)!.Store);
        Assert.DoesNotContain("store", System.Text.Encoding.UTF8.GetString(HubPassCrypto.FromB64(plain.Pass!.Split('.')[0])!)); // plain passes unchanged
        // CheckCard: a request is good once
        var req = Req(card, _clock);
        Assert.Equal(id, pass.CheckCard(req, out _));
        Assert.Null(pass.CheckCard(req, out var why));
        Assert.Equal("used", why);
    }

    private static HubPassCrypto.PassRequest Req(ECDsa card, DateTimeOffset at)
    {
        var spki = card.ExportSubjectPublicKeyInfo();
        var nonce = HubPassCrypto.B64(RandomNumberGenerator.GetBytes(18));
        var sig = card.SignData(HubPassCrypto.RequestText(HubPassCrypto.PassId(spki), at.ToUnixTimeSeconds(), nonce), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return new(HubPassCrypto.B64(spki), at.ToUnixTimeSeconds(), nonce, HubPassCrypto.B64(sig));
    }

    [Fact]
    public void MaxPairs_CapsConcurrentPairsSeparatelyFromRelay()
    {
        var hub = Hub();
        var s = Svc(hub, c => c.MaxPairs = 2);

        // Pair 1
        Assert.Equal("waiting", s.Request(10, 20, Cab(10, 1), 1, PassA).State);
        Assert.Equal("paired", s.Request(20, 10, Cab(20, 2), 2, PassB).State);
        // Pair 2
        Assert.Equal("waiting", s.Request(30, 40, Cab(30, 1), 1, "DDDDDDDDDDDDDDDDDDDDDD").State);
        Assert.Equal("paired", s.Request(40, 30, Cab(40, 2), 2, "EEEEEEEEEEEEEEEEEEEEEE").State);
        Assert.Equal(2, s.PairCount);

        // Pair 3 hits MaxPairs cap (503) instead of consuming more relay sessions
        Assert.Equal("waiting", s.Request(50, 60, Cab(50, 1), 1, "FFFFFFFFFFFFFFFFFFFFFF").State);
        var capped = s.Request(60, 50, Cab(60, 2), 2, "GGGGGGGGGGGGGGGGGGGGGG");
        Assert.Equal(503, capped.Status);
        Assert.Equal(2, s.PairCount);

        // Canceling one pair frees capacity
        Assert.True(s.Cancel(10));
        Assert.Equal("paired", s.Request(60, 50, Cab(60, 2), 2, "GGGGGGGGGGGGGGGGGGGGGG").State);
        Assert.Equal(2, s.PairCount);
    }

    [Fact]
    public void Controller_RequiresVerifiedPilotProof_AndBindsCardToProof()
    {
        var hub = Hub();
        var svc = Svc(hub);
        var pass = new HubPassService(new HubPassConfigurations { Enabled = true }, _dir, null, () => _clock);
        using var cardA = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cardB = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var passIdA = HubPassCrypto.PassId(cardA.ExportSubjectPublicKeyInfo());
        var passIdB = HubPassCrypto.PassId(cardB.ExportSubjectPublicKeyInfo());

        PartnerStoreController Make(Dictionary<uint, string>? proofs)
        {
            var http = new DefaultHttpContext();
            if (proofs is not null) http.Items[PilotProof.VerifiedItem] = proofs;
            return new PartnerStoreController(svc, pass)
            {
                ControllerContext = new ControllerContext { HttpContext = http },
            };
        }

        // POST without X-Pilot-Proof -> 403
        var noProof = Assert.IsType<ObjectResult>(Make(null).Ask("10", new PartnerStoreController.Body(20, Cab(21, 1), 1, Req(cardA, _clock))));
        Assert.Equal(403, noProof.StatusCode);

        // POST with X-Pilot-Proof for cardA, but body.Card signed by cardB -> 403
        var mismatch = Assert.IsType<ObjectResult>(Make(new Dictionary<uint, string> { [10u] = passIdA })
            .Ask("10", new PartnerStoreController.Body(20, Cab(21, 1), 1, Req(cardB, _clock))));
        Assert.Equal(403, mismatch.StatusCode);

        // POST with matching X-Pilot-Proof and body.Card -> 200
        var ok = Assert.IsType<OkObjectResult>(Make(new Dictionary<uint, string> { [10u] = passIdA })
            .Ask("10", new PartnerStoreController.Body(20, Cab(21, 1), 1, Req(cardA, _clock))));
        Assert.Equal(200, ok.StatusCode);

        // DELETE without X-Pilot-Proof (or with wrong pilot's proof) -> 403
        Assert.Equal(403, Assert.IsType<ObjectResult>(Make(null).Stop("10")).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(Make(new Dictionary<uint, string> { [20u] = passIdB }).Stop("10")).StatusCode);

        // DELETE with verified proof for pilot 10 -> 200
        Assert.Equal(200, Assert.IsType<OkObjectResult>(Make(new Dictionary<uint, string> { [10u] = passIdA }).Stop("10")).StatusCode);
    }

}
