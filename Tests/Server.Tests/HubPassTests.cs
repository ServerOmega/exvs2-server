using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Exvs2.Master.Protocol;
using ServerInfinite.HubPass;
using ServerInfinite.Lobbies;
using NetworkAccess = ServerInfinite.Lobbies.NetworkAccess;
using ServerInfinite.MasterList;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-11-20 card sign-in] Hub passes (POST /hub/pass), the public paths and the master list's hub address.</summary>
public sealed class HubPassTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hub-pass-").FullName;
    private DateTimeOffset _now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private HubPassService Svc(Action<HubPassConfigurations>? edit = null)
    {
        var c = new HubPassConfigurations { Enabled = true };
        edit?.Invoke(c);
        return new HubPassService(c, _dir, null, () => _now);
    }

    /// <summary>What the Client sends (same text and format as exvs2-lm-standin CardSignin.MakeRequest).</summary>
    private static HubPassCrypto.PassRequest Req(ECDsa card, DateTimeOffset at, string? nonce = null)
    {
        var spki = card.ExportSubjectPublicKeyInfo();
        nonce ??= HubPassCrypto.B64(RandomNumberGenerator.GetBytes(18));
        var sig = card.SignData(HubPassCrypto.RequestText(HubPassCrypto.PassId(spki), at.ToUnixTimeSeconds(), nonce), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return new(HubPassCrypto.B64(spki), at.ToUnixTimeSeconds(), nonce, HubPassCrypto.B64(sig));
    }

    [Fact]
    public void Pass_IsSignedForTheCard_AndVerifiesWithThePublicKey()
    {
        var s = Svc();
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var r = s.Issue(Req(card, _now), "198.51.100.7");
        Assert.Equal(200, r.Status);
        using var pub = HubPassCrypto.ImportPublic(s.PublicKey)!;
        var claims = HubPassCrypto.VerifyPass(r.Pass!, pub, _now)!;
        Assert.Equal(HubPassCrypto.PassId(card.ExportSubjectPublicKeyInfo()), claims.Card);
        Assert.Equal(s.Issuer, claims.Iss);
        Assert.Equal(15 * 60, claims.Exp - claims.Iat);
        Assert.StartsWith("mm-", s.Issuer);
        Assert.Equal(1, s.CardCount);
        // Key survives a restart (same issuer, same key).
        s.Flush();
        var s2 = Svc();
        Assert.Equal(s.Issuer, s2.Issuer);
        Assert.Equal(1, s2.CardCount);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_dir, "Data/hub-pass/issuer.key")));
    }

    [Fact]
    public void ForgedRequest_WrongCard_Clock_Replay_Banned_AreRefused()
    {
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var id = HubPassCrypto.PassId(card.ExportSubjectPublicKeyInfo());
        var s = Svc(c => c.BannedCards = new() { HubPassCrypto.PassId(other.ExportSubjectPublicKeyInfo()) });
        // Someone else's public key with this card's signature (asking a pass for a card you don't hold).
        var swapped = Req(card, _now) with { Card = HubPassCrypto.B64(other.ExportSubjectPublicKeyInfo()) };
        Assert.Equal(403, s.Issue(swapped, "1.2.3.4").Status);
        Assert.Equal(400, s.Issue(Req(card, _now.AddMinutes(-10)), "1.2.3.4").Status);
        var once = Req(card, _now);
        Assert.Equal(200, s.Issue(once, "1.2.3.4").Status);
        Assert.Equal(403, s.Issue(once, "1.2.3.4").Status);
        Assert.Equal(403, s.Issue(Req(other, _now), "1.2.3.4").Status);
        Assert.Equal(403, s.Issue(null, "1.2.3.4").Status);
        Assert.Equal(403, s.Issue(new("not-a-key", _now.ToUnixTimeSeconds(), "abcdefghijklmnopqr", "x"), "1.2.3.4").Status);
        Assert.Equal(1, s.CardCount);
        _ = id;
    }

    [Fact]
    public void NewCardsPerAddressPerDay_Limit_KnownCardsStillGetPasses()
    {
        var s = Svc(c => c.NewCardsPerIpPerDay = 2);
        var cards = Enumerable.Range(0, 3).Select(_ => ECDsa.Create(ECCurve.NamedCurves.nistP256)).ToList();
        Assert.Equal(200, s.Issue(Req(cards[0], _now), "9.9.9.9").Status);
        Assert.Equal(200, s.Issue(Req(cards[1], _now), "9.9.9.9").Status);
        Assert.Equal(429, s.Issue(Req(cards[2], _now), "9.9.9.9").Status);
        Assert.Equal(200, s.Issue(Req(cards[0], _now), "9.9.9.9").Status);   // already registered
        Assert.Equal(200, s.Issue(Req(cards[2], _now), "8.8.8.8").Status);   // another address
        _now = _now.AddDays(1);
        using var d = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal(200, s.Issue(Req(d, _now), "9.9.9.9").Status);          // next day
    }

    [Fact]
    public void Off_Is404_AndThePathsArePublicOnlyWhenOn()
    {
        using var card = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal(404, Svc(c => c.Enabled = false).Issue(Req(card, _now), "1.1.1.1").Status);
        var internet = IPAddress.Parse("203.0.113.50");
        Assert.True(NetworkAccess.IsHubPassPath("/hub/pass"));
        Assert.True(NetworkAccess.IsHubPassPath("/hub/pass-key"));
        Assert.False(NetworkAccess.IsHubPassPath("/hub/pass/x"));
        Assert.True(NetworkAccess.IsAllowed(AccessMode.PublicMatchmaker, "/hub/pass", internet, publicHubPass: true));
        Assert.False(NetworkAccess.IsAllowed(AccessMode.PublicMatchmaker, "/hub/pass", internet, publicHubPass: false));
        Assert.False(NetworkAccess.IsAllowed(AccessMode.PublicMatchmaker, "/hub/other", internet, publicHubPass: true));
    }

    [Fact]
    public void IssuerId_FromConfig_WhenValid()
    {
        Assert.Equal("la", Svc(c => c.IssuerId = "la").Issuer);
        Assert.StartsWith("mm-", Svc(c => c.IssuerId = "bad id!").Issuer);
    }

    // ---- master list: hub address ----

    [Fact]
    public void Publisher_SendsHubOnlyWhenShared_CardSigninNeedsKeyAndHubPass()
    {
        var key = HubPassCrypto.Fingerprint(ECDsa.Create(ECCurve.NamedCurves.nistP256).ExportSubjectPublicKeyInfo());
        var cfg = new CardServerConfig();
        cfg.MasterServer.HubHost = "hub.example.net";
        Assert.Null(MasterPublisher.HubFor(cfg));                         // ShareHub off
        cfg.MasterServer.ShareHub = true;
        var h = MasterPublisher.HubFor(cfg)!;
        Assert.Equal(("hub.example.net", 48100, false), (h.Host, h.Port, h.CardSignin));
        cfg.HubPass.Enabled = true;
        Assert.False(MasterPublisher.HubFor(cfg)!.CardSignin);           // no key fingerprint yet
        cfg.MasterServer.HubKey = key;
        cfg.MasterServer.HubPort = 48101;
        h = MasterPublisher.HubFor(cfg)!;
        Assert.True(h.CardSignin); Assert.Equal(key, h.HubKey); Assert.Equal(48101, h.Port);
        cfg.MasterServer.HubHost = "bad host!";
        Assert.Null(MasterPublisher.HubFor(cfg));
        cfg.MasterServer.HubHost = "198.51.100.11"; cfg.MasterServer.HubPort = 70000;
        Assert.Null(MasterPublisher.HubFor(cfg));
        // The heartbeat JSON never has a token or a code in it.
        cfg.MasterServer.HubPort = 48100;
        var json = JsonSerializer.Serialize(new HeartbeatRequest { Hub = MasterPublisher.HubFor(cfg) });
        Assert.Contains("\"hub\":{\"host\":\"198.51.100.11\",\"port\":48100,\"cardSignin\":true,\"hubKey\":\"" + key + "\"}", json);
    }

    [Fact]
    public void HubInfo_CleanHost()
    {
        Assert.Equal("hub.example.net", HubInfo.CleanHost(" Hub.Example.Net. "));
        Assert.Equal("::1", HubInfo.CleanHost("[::1]"));
        Assert.Null(HubInfo.CleanHost("http://hub.example.net"));
        Assert.Null(HubInfo.CleanHost("hub"));
        Assert.Null(HubInfo.CleanHost("-bad.example.net"));
        Assert.Null(HubInfo.CleanHost(new string('a', 300) + ".net"));
    }
}
