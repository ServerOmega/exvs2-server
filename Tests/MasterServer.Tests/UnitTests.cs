using System.Net;
using System.Text;
using Exvs2.Master;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Exvs2.Master.Auth;
using Exvs2.Master.Protocol;
using Exvs2.Master.Registry;
using Xunit;

namespace MasterServer.Tests;

public class SigningTests
{
    [Fact]
    public void Sign_then_verify_roundtrips_and_detects_tampering()
    {
        var key = new byte[32]; key[0] = 7;
        var body = Encoding.UTF8.GetBytes("{\"name\":\"x\"}");
        var sig = MasterSigning.Sign(key, "POST", "/api/v1/heartbeat", 1000, "abcdefghijklmnop", body);
        Assert.True(MasterSigning.Verify(key, "post", "/api/v1/heartbeat", 1000, "abcdefghijklmnop", body, sig));
        Assert.False(MasterSigning.Verify(key, "POST", "/api/v1/heartbeat", 1001, "abcdefghijklmnop", body, sig));
        Assert.False(MasterSigning.Verify(key, "POST", "/api/v1/deregister", 1000, "abcdefghijklmnop", body, sig));
        Assert.False(MasterSigning.Verify(key, "POST", "/api/v1/heartbeat", 1000, "abcdefghijklmnop", Encoding.UTF8.GetBytes("{\"name\":\"y\"}"), sig));
        var other = (byte[])key.Clone(); other[1] = 1;
        Assert.False(MasterSigning.Verify(other, "POST", "/api/v1/heartbeat", 1000, "abcdefghijklmnop", body, sig));
    }

    [Theory]
    [InlineData("srv-0011223344:" + "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", true)]
    [InlineData("# comment\n\nsrv-abc:" + "AAAAAAAAAAAAAAAAAAAAAA", true)]
    [InlineData("srv-abc:short", false)]
    [InlineData("no-colon", false)]
    [InlineData("bad id!:AAAAAAAAAAAAAAAAAAAAAA", false)]
    [InlineData("", false)]
    public void Credential_parsing(string text, bool ok)
    {
        Assert.Equal(ok, MasterSigning.TryParseCredential(text, out _, out _));
    }
}

public class KeyStoreAndVerifierTests
{
    private static (SignatureVerifier v, KeyStore ks, FakeClock clock, KeyStore.Issued issued, TempDir dir) Make()
    {
        var dir = new TempDir();
        var clock = new FakeClock();
        var ks = new KeyStore(Path.Combine(dir.Path, "keys.json"), clock);
        var issued = ks.Add("LA");
        return (new SignatureVerifier(ks, new NonceCache(), clock, () => 120), ks, clock, issued, dir);
    }

    private static (string ts, string nonce, string sig) SignNow(KeyStore.Issued issued, FakeClock clock, byte[] body, string path = "/api/v1/heartbeat", string? nonce = null)
    {
        MasterSigning.TryParseCredential(issued.Credential, out _, out var key);
        var ts = new DateTimeOffset(clock.UtcNow).ToUnixTimeSeconds();
        nonce ??= MasterSigning.NewNonce();
        return (ts.ToString(), nonce, MasterSigning.Sign(key, "POST", path, ts, nonce, body));
    }

    [Fact]
    public void Issued_key_persists_with_owner_only_permissions_and_reloads()
    {
        var (_, ks, _, issued, dir) = Make();
        using var _d = dir;
        Assert.StartsWith("srv-", issued.Id);
        Assert.StartsWith(issued.Id + ":", issued.Credential);
        var again = new KeyStore(ks.Path);
        Assert.Single(again.List());
        Assert.Equal("LA", again.Find(issued.Id)!.Label);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(ks.Path));
    }

    [Fact]
    public void Running_store_sees_cli_disable_and_remove()
    {
        // The service and the CLI each have their own KeyStore on one keys.json (CLI = a second process).
        var (_, ks, _, issued, dir) = Make();
        using var _d = dir;
        var cli = new KeyStore(ks.Path);
        Assert.True(cli.SetEnabled(issued.Id, false));
        File.SetLastWriteTimeUtc(ks.Path, DateTime.UtcNow.AddSeconds(5));
        Assert.False(ks.Find(issued.Id)!.Enabled);
        var cli2 = new KeyStore(ks.Path);
        var added = cli2.Add("France");
        Assert.True(cli2.Remove(issued.Id));
        File.SetLastWriteTimeUtc(ks.Path, DateTime.UtcNow.AddSeconds(10));
        Assert.Null(ks.Find(issued.Id));
        Assert.NotNull(ks.Find(added.Id));
        // A change made by the service itself is kept (and written) as before.
        Assert.True(ks.SetEnabled(added.Id, false));
        Assert.False(new KeyStore(ks.Path).Find(added.Id)!.Enabled);
    }

    [Fact]
    public void Forwarded_for_uses_the_entry_added_by_the_local_proxy()
    {
        var o = new MasterOptions { TrustForwardedFor = true };
        var h = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        h.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
        h.Request.Headers["X-Forwarded-For"] = "1.2.3.4, 203.0.113.9";
        Assert.Equal("203.0.113.9", Exvs2.Master.Web.MasterApi.ClientAddress(h, o));
        h.Request.Headers["X-Forwarded-For"] = "203.0.113.10";
        Assert.Equal("203.0.113.10", Exvs2.Master.Web.MasterApi.ClientAddress(h, o));
        o.TrustForwardedFor = false;
        Assert.Equal("127.0.0.1", Exvs2.Master.Web.MasterApi.ClientAddress(h, o));
        var remote = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        remote.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("198.51.100.7");
        remote.Request.Headers["X-Forwarded-For"] = "1.2.3.4";
        Assert.Equal("198.51.100.7", Exvs2.Master.Web.MasterApi.ClientAddress(remote, new MasterOptions { TrustForwardedFor = true }));
    }

    [Fact]
    public void Valid_signature_is_accepted_once_then_replay_refused()
    {
        var (v, _, clock, issued, dir) = Make();
        using var _d = dir;
        var body = Encoding.UTF8.GetBytes("{}");
        var (ts, nonce, sig) = SignNow(issued, clock, body);
        Assert.True(v.Verify("POST", "/api/v1/heartbeat", issued.Id, ts, nonce, sig, body).Ok);
        var again = v.Verify("POST", "/api/v1/heartbeat", issued.Id, ts, nonce, sig, body);
        Assert.False(again.Ok);
        Assert.Equal("replay", again.Error);
    }

    [Fact]
    public void Old_or_future_timestamps_are_refused()
    {
        var (v, _, clock, issued, dir) = Make();
        using var _d = dir;
        var body = Encoding.UTF8.GetBytes("{}");
        var (ts, nonce, sig) = SignNow(issued, clock, body);
        clock.Advance(121);
        Assert.Equal("clock", v.Verify("POST", "/api/v1/heartbeat", issued.Id, ts, nonce, sig, body).Error);
        clock.Advance(-242);
        Assert.Equal("clock", v.Verify("POST", "/api/v1/heartbeat", issued.Id, ts, nonce, sig, body).Error);
    }

    [Fact]
    public void Wrong_key_unknown_server_and_missing_headers_are_unauthorized()
    {
        var (v, ks, clock, issued, dir) = Make();
        using var _d = dir;
        var other = ks.Add("other");
        var body = Encoding.UTF8.GetBytes("{}");
        var (ts, nonce, sig) = SignNow(other, clock, body);
        Assert.Equal("unauthorized", v.Verify("POST", "/api/v1/heartbeat", issued.Id, ts, nonce, sig, body).Error);
        Assert.Equal("unauthorized", v.Verify("POST", "/api/v1/heartbeat", "srv-nope", ts, nonce, sig, body).Error);
        Assert.Equal("unsigned", v.Verify("POST", "/api/v1/heartbeat", issued.Id, null, nonce, sig, body).Error);
        Assert.Equal("unsigned", v.Verify("POST", "/api/v1/heartbeat", issued.Id, ts, "short", sig, body).Error);
    }

    [Fact]
    public void Disabled_key_is_refused_and_reenabled_key_works()
    {
        var (v, ks, clock, issued, dir) = Make();
        using var _d = dir;
        var body = Encoding.UTF8.GetBytes("{}");
        ks.SetEnabled(issued.Id, false);
        var (ts, nonce, sig) = SignNow(issued, clock, body);
        Assert.Equal("disabled", v.Verify("POST", "/api/v1/heartbeat", issued.Id, ts, nonce, sig, body).Error);
        ks.SetEnabled(issued.Id, true);
        var (ts2, n2, s2) = SignNow(issued, clock, body);
        Assert.True(v.Verify("POST", "/api/v1/heartbeat", issued.Id, ts2, n2, s2, body).Ok);
    }

    [Fact]
    public void Removed_key_is_unauthorized()
    {
        var (v, ks, clock, issued, dir) = Make();
        using var _d = dir;
        ks.Remove(issued.Id);
        var body = Encoding.UTF8.GetBytes("{}");
        var (ts, nonce, sig) = SignNow(issued, clock, body);
        Assert.Equal("unauthorized", v.Verify("POST", "/api/v1/heartbeat", issued.Id, ts, nonce, sig, body).Error);
    }
}

public class EndpointRuleTests
{
    [Theory]
    [InlineData("mm.example.net:28080", "http://mm.example.net:28080")]
    [InlineData("http://MM.Example.net:28080/", "http://mm.example.net:28080")]
    [InlineData("http://mm.example.net:28080/match", "http://mm.example.net:28080")]
    [InlineData("https://mm.example.net/status", "https://mm.example.net")]
    [InlineData("http://8.8.8.8:28080", "http://8.8.8.8:28080")]
    public void Public_endpoints_normalize(string raw, string want) => Assert.Equal(want, EndpointRules.Normalize(raw, false, out _));

    [Theory]
    [InlineData("http://127.0.0.1:28080")]
    [InlineData("http://localhost:28080")]
    [InlineData("http://192.168.1.10:28080")]
    [InlineData("http://10.0.0.5")]
    [InlineData("http://172.20.1.1")]
    [InlineData("http://100.64.1.1")]
    [InlineData("http://169.254.1.1")]
    [InlineData("http://[::1]:28080")]
    [InlineData("http://[fd00::1]:28080")]
    [InlineData("http://myhost:28080")]
    public void Private_endpoints_are_refused_unless_allowed(string raw)
    {
        Assert.Null(EndpointRules.Normalize(raw, false, out var p));
        Assert.NotNull(p);
        Assert.NotNull(EndpointRules.Normalize(raw, true, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("ftp://mm.example.net")]
    [InlineData("http://user:pw@mm.example.net")]
    [InlineData("http://mm.example.net/?x=1")]
    [InlineData("http://mm.example.net/some/path")]
    public void Bad_endpoints_are_refused(string raw) => Assert.Null(EndpointRules.Normalize(raw, true, out _));
}

public class RegistryTests
{
    private readonly FakeClock _clock = new();
    private readonly MasterOptions _o = new() { AllowPrivateEndpoints = false, StaleAfterSeconds = 95, ForgetAfterSeconds = 900, MaxServers = 3 };
    private ServerRegistry Reg() => new(() => _o, _clock);

    private static HeartbeatRequest Hb(string name, string ep, int online = 0, string region = "US-West", string gv = "IB-1.13-b106547", string ver = "0.7.0+abc1234", bool listed = true) =>
        new() { Name = name, Endpoint = ep, Online = online, Region = region, GameVersion = gv, Version = ver, Listed = listed };

    [Fact]
    public void Heartbeat_registers_and_cleans_fields()
    {
        var r = Reg();
        var res = r.Upsert("srv-a", "label", new HeartbeatRequest
        {
            Name = "  LA\u0007 <b>Main</b>  ", Endpoint = "mm.example.net:28080", Version = "0.7.0+abc 1234;rm", Online = -5, Searching = 999999,
            Lms = Enumerable.Range(0, 40).Select(i => new LmSummary { Id = "lm" + i, Name = "", MaxCabs = 99 }).ToList(),
        }, "203.0.113.9");
        Assert.True(res.Ok);
        var row = Assert.Single(r.Query(new ListFilter(), _ => true));
        Assert.Equal("LA bMain/b", row.Name);
        Assert.Equal("0.7.0+abc1234rm", row.Version);
        Assert.Equal(0, row.Online);
        Assert.Equal(ServerRegistry.CountMax, row.Searching);
        Assert.Equal(ServerRegistry.MaxLms, row.Lms.Count);
        Assert.All(row.Lms, l => Assert.Equal(16, l.MaxCabs));
        Assert.Equal("http://mm.example.net:28080/match", row.MatchUrl);
        Assert.Contains(res.Warnings, w => w.Contains("LMs"));
    }

    [Fact]
    public void Hub_address_is_cleaned_private_refused_and_card_signin_needs_a_key()   // [2026-11-20 card sign-in]
    {
        var r = Reg();
        const string fp = "AbCdEfGhIjKlMnOpQrStUvWxYz0123456789-_ABCDE";
        var a = Hb("A", "a.example.net"); a.Hub = new HubInfo { Host = "Hub.Example.NET", Port = 48100, CardSignin = true, HubKey = fp };
        var b = Hb("B", "b.example.net"); b.Hub = new HubInfo { Host = "192.168.1.10", Port = 48100, CardSignin = true, HubKey = fp };
        var c = Hb("C", "c.example.net"); c.Hub = new HubInfo { Host = "c-hub.example.net", Port = 48100, CardSignin = true, HubKey = "short" };
        Assert.True(r.Upsert("srv-a", "a", a, "x").Ok);
        var rb = r.Upsert("srv-b", "b", b, "x"); Assert.True(rb.Ok); Assert.Contains(rb.Warnings, w => w.Contains("public address"));
        var rc = r.Upsert("srv-c", "c", c, "x"); Assert.True(rc.Ok); Assert.Contains(rc.Warnings, w => w.Contains("fingerprint"));
        var rows = r.Query(new ListFilter(), _ => true).ToDictionary(x => x.Id);
        Assert.Equal(("hub.example.net", 48100, true, fp), (rows["srv-a"].Hub!.Host, rows["srv-a"].Hub!.Port, rows["srv-a"].Hub!.CardSignin, rows["srv-a"].Hub!.HubKey));
        Assert.Null(rows["srv-b"].Hub);
        Assert.False(rows["srv-c"].Hub!.CardSignin);
        Assert.Null(rows["srv-c"].Hub!.HubKey);
        var json = System.Text.Json.JsonSerializer.Serialize(rows["srv-a"]);
        Assert.DoesNotContain("token", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Region_code_and_caps_are_cleaned_listed_and_filterable()
    {
        var r = Reg();
        var a = Hb("A", "a.example.net"); a.RegionCode = "na"; a.Caps = new() { "multi-master-v1", "evil-cap", "multi-master-v1" };
        var b = Hb("B", "b.example.net"); b.RegionCode = "Mars";
        var c = Hb("C", "c.example.net");   // older server
        Assert.True(r.Upsert("srv-a", "a", a, "x").Ok); Assert.True(r.Upsert("srv-b", "b", b, "x").Ok); Assert.True(r.Upsert("srv-c", "c", c, "x").Ok);
        var rows = r.Query(new ListFilter(), _ => true).ToDictionary(x => x.Name);
        Assert.Equal("NA", rows["A"].RegionCode);
        Assert.Equal(new[] { "multi-master-v1" }, rows["A"].Caps);
        Assert.Equal("", rows["B"].RegionCode);
        Assert.Equal("", rows["C"].RegionCode);
        Assert.Empty(rows["C"].Caps);
        Assert.Equal("A", Assert.Single(r.Query(new ListFilter { RegionCode = "na" }, _ => true)).Name);
        Assert.Empty(r.Query(new ListFilter { RegionCode = "Mars" }, _ => true));
    }

    [Fact]
    public void Connection_filter_policy_is_listed_and_filterable()
    {
        var r = Reg();
        var a = Hb("A", "a.example.net"); a.ConnFilter = new ConnFilterInfo { Enabled = true, VerifiedWired = true, WidenAfterSeconds = 99999 };
        var b = Hb("B", "b.example.net"); b.ConnFilter = new ConnFilterInfo { Enabled = false, VerifiedWired = true };
        var c = Hb("C", "c.example.net");   // older server: says nothing
        Assert.True(r.Upsert("srv-a", "a", a, "x").Ok); Assert.True(r.Upsert("srv-b", "b", b, "x").Ok); Assert.True(r.Upsert("srv-c", "c", c, "x").Ok);
        var rows = r.Query(new ListFilter(), _ => true).ToDictionary(x => x.Name);
        Assert.True(rows["A"].ConnFilter!.Enabled);
        Assert.Equal(3600, rows["A"].ConnFilter!.WidenAfterSeconds);
        Assert.False(rows["B"].ConnFilter!.VerifiedWired);   // not enforcing = nothing verified
        Assert.Null(rows["C"].ConnFilter);
        Assert.Equal("A", Assert.Single(r.Query(new ListFilter { ConnFilterOnly = true }, _ => true)).Name);
    }

    [Fact]
    public void QualityPolicyIsCleaned()
    {
        var bad = new ConnFilterInfo { Enabled = true, Bars = true, WidenSteps = new[] { 120, -5, 60, 99999, 60, 30, 10 }, AllowNeverWiden = true, MaxPairRttMs = 5000 }.Cleaned();
        Assert.True(bad.Bars);
        Assert.Equal(new[] { 10, 30, 60, 120 }, bad.WidenSteps);
        Assert.Equal(1000, bad.MaxPairRttMs);
        var off = new ConnFilterInfo { Enabled = false, Bars = true, WidenSteps = new[] { 60 }, AllowNeverWiden = true, MaxPairRttMs = 200 }.Cleaned();
        Assert.False(off.Bars);
        Assert.Null(off.WidenSteps);
        Assert.False(off.AllowNeverWiden);
        Assert.Equal(0, off.MaxPairRttMs);
    }

    [Fact]
    public void Empty_name_falls_back_to_key_label()
    {
        var r = Reg();
        Assert.True(r.Upsert("srv-a", "France", Hb("", "mm.example.net"), "x").Ok);
        Assert.Equal("France", r.Query(new ListFilter(), _ => true)[0].Name);
    }

    [Fact]
    public void Stale_servers_are_hidden_then_forgotten()
    {
        var r = Reg();
        r.Upsert("srv-a", "a", Hb("A", "a.example.net"), "x");
        _clock.Advance(90);
        Assert.Single(r.Query(new ListFilter(), _ => true));
        _clock.Advance(10);
        Assert.Empty(r.Query(new ListFilter(), _ => true));
        Assert.Single(r.All());
        Assert.Equal(0, r.Sweep());
        _clock.Advance(900);
        Assert.Equal(1, r.Sweep());
        Assert.Empty(r.All());
    }

    [Fact]
    public void Fresh_heartbeat_revives_a_stale_server()
    {
        var r = Reg();
        r.Upsert("srv-a", "a", Hb("A", "a.example.net"), "x");
        _clock.Advance(200);
        Assert.Empty(r.Query(new ListFilter(), _ => true));
        r.Upsert("srv-a", "a", Hb("A", "a.example.net"), "x");
        Assert.Single(r.Query(new ListFilter(), _ => true));
    }

    [Fact]
    public void Unlisted_and_disabled_key_servers_stay_off_the_list()
    {
        var r = Reg();
        r.Upsert("srv-a", "a", Hb("A", "a.example.net", listed: false), "x");
        r.Upsert("srv-b", "b", Hb("B", "b.example.net"), "x");
        r.Upsert("srv-c", "c", Hb("C", "c.example.net"), "x");
        var rows = r.Query(new ListFilter(), id => id != "srv-c");
        Assert.Equal(new[] { "srv-b" }, rows.Select(x => x.Id));
    }

    [Fact]
    public void Same_endpoint_from_another_key_is_refused_until_stale()
    {
        var r = Reg();
        Assert.True(r.Upsert("srv-a", "a", Hb("A", "same.example.net:28080"), "x").Ok);
        var dup = r.Upsert("srv-b", "b", Hb("B", "http://same.example.net:28080/match"), "x");
        Assert.False(dup.Ok);
        Assert.Contains("another", dup.Error);
        _clock.Advance(100);
        Assert.True(r.Upsert("srv-b", "b", Hb("B", "same.example.net:28080"), "x").Ok);
    }

    [Fact]
    public void Endpoint_of_a_removed_or_disabled_key_is_free_for_a_reissued_key()
    {
        var r = Reg();
        Assert.True(r.Upsert("srv-a", "a", Hb("A", "same.example.net:28080"), "x").Ok);
        // srv-a's key was removed (CLI) and srv-b issued for the same server: no 409 while srv-a's row is still fresh.
        var res = r.Upsert("srv-b", "b", Hb("A", "same.example.net:28080"), "x", id => id != "srv-a");
        Assert.True(res.Ok, res.Error);
        // An active key still keeps its endpoint.
        Assert.False(r.Upsert("srv-c", "c", Hb("C", "same.example.net:28080"), "x", _ => true).Ok);
    }

    [Fact]
    public void Private_endpoint_refused_by_default()
    {
        var r = Reg();
        var res = r.Upsert("srv-a", "a", Hb("A", "http://192.168.1.5:28080"), "x");
        Assert.False(res.Ok);
        _o.AllowPrivateEndpoints = true;
        Assert.True(r.Upsert("srv-a", "a", Hb("A", "http://192.168.1.5:28080"), "x").Ok);
    }

    [Fact]
    public void Server_cap_is_enforced_for_new_servers_only()
    {
        var r = Reg();
        for (var i = 0; i < 3; i++) Assert.True(r.Upsert("srv-" + i, "l", Hb("S" + i, $"s{i}.example.net"), "x").Ok);
        Assert.False(r.Upsert("srv-9", "l", Hb("S9", "s9.example.net"), "x").Ok);
        Assert.True(r.Upsert("srv-0", "l", Hb("S0", "s0.example.net", online: 3), "x").Ok);
    }

    [Fact]
    public void Endpoint_change_clears_verification()
    {
        var r = Reg();
        r.Upsert("srv-a", "a", Hb("A", "a.example.net"), "x");
        r.MarkVerified("srv-a", "http://a.example.net", true, null);
        Assert.True(r.Query(new ListFilter { VerifiedOnly = true }, _ => true).Single().Verified);
        r.Upsert("srv-a", "a", Hb("A", "a2.example.net"), "x");
        Assert.Empty(r.Query(new ListFilter { VerifiedOnly = true }, _ => true));
        _o.RequireVerified = true;
        Assert.Empty(r.Query(new ListFilter(), _ => true));
    }

    [Fact]
    public void Filters_and_sorting()
    {
        var r = Reg();
        _o.MaxServers = 10;
        r.Upsert("srv-a", "a", Hb("Alpha LA", "a.example.net", online: 5, region: "US-West", ver: "0.7.0+aaa"), "x");
        _clock.Advance(1);
        r.Upsert("srv-b", "b", Hb("Bravo Paris", "b.example.net", online: 12, region: "EU", ver: "0.6.2"), "x");
        _clock.Advance(1);
        r.Upsert("srv-c", "c", new HeartbeatRequest { Name = "Charlie Tokyo", Endpoint = "c.example.net", Online = 0, Region = "JP", GameVersion = "IB-1.12", Version = "0.7.0+ccc",
            Lms = { new LmSummary { Id = "main", Name = "Main", MaxCabs = 8 } } }, "x");
        string[] Ids(ListFilter f) => r.Query(f, _ => true).Select(x => x.Id).ToArray();
        Assert.Equal(new[] { "srv-b", "srv-a", "srv-c" }, Ids(new ListFilter()));
        Assert.Equal(new[] { "srv-a", "srv-b", "srv-c" }, Ids(new ListFilter { Sort = "name" }));
        Assert.Equal(new[] { "srv-c", "srv-b", "srv-a" }, Ids(new ListFilter { Sort = "newest" }));
        Assert.Equal(new[] { "srv-b", "srv-c", "srv-a" }, Ids(new ListFilter { Sort = "region" }));
        Assert.Equal(new[] { "srv-b" }, Ids(new ListFilter { Region = "eu" }));
        Assert.Equal(new[] { "srv-c" }, Ids(new ListFilter { GameVersion = "IB-1.12" }));
        Assert.Equal(new[] { "srv-a", "srv-c" }, Ids(new ListFilter { Version = "0.7", Sort = "name" }));
        Assert.Equal(new[] { "srv-c" }, Ids(new ListFilter { Q = "tokyo" }));
        Assert.Equal(new[] { "srv-b", "srv-a" }, Ids(new ListFilter { MinOnline = 1 }));
        Assert.Equal(new[] { "srv-c" }, Ids(new ListFilter { HasLms = true }));
        Assert.Single(Ids(new ListFilter { Limit = 1 }));
    }

    [Fact]
    public void Remove_drops_registration()
    {
        var r = Reg();
        r.Upsert("srv-a", "a", Hb("A", "a.example.net"), "x");
        Assert.True(r.Remove("srv-a"));
        Assert.Empty(r.All());
    }
}

public class LimiterTests
{
    [Fact]
    public void Burst_then_refill_per_key()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var l = new TokenBucketLimiter(60, 3, () => now);
        Assert.True(l.TryTake("a")); Assert.True(l.TryTake("a")); Assert.True(l.TryTake("a"));
        Assert.False(l.TryTake("a"));
        Assert.True(l.IsEmpty("a"));
        Assert.True(l.TryTake("b"));
        now = now.AddSeconds(1);
        Assert.True(l.TryTake("a"));
        Assert.False(l.TryTake("a"));
        now = now.AddMinutes(10);
        Assert.True(l.TryTake("a")); Assert.True(l.TryTake("a")); Assert.True(l.TryTake("a")); Assert.False(l.TryTake("a"));
    }

    [Fact]
    public void Nonce_cache_expires_entries()
    {
        var c = new NonceCache();
        var t = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.True(c.TryUse("s", "n1", t, t.AddSeconds(10)));
        Assert.False(c.TryUse("s", "n1", t.AddSeconds(5), t.AddSeconds(15)));
        Assert.True(c.TryUse("other", "n1", t, t.AddSeconds(10)));
        Assert.True(c.TryUse("s", "n1", t.AddSeconds(11), t.AddSeconds(21)));
    }
}

public class OperatorPasswordTests
{
    [Fact]
    public void Hash_and_check()
    {
        var h = OperatorAuth.Hash("correct horse battery");
        Assert.StartsWith("pbkdf2-sha256$", h);
        Assert.True(OperatorAuth.Check("correct horse battery", h));
        Assert.False(OperatorAuth.Check("wrong", h));
        Assert.False(OperatorAuth.Check("x", "garbage"));
    }

    [Fact]
    public void Web_Ui_Needs_A_Password_Session_Even_On_This_Machine()
    {
        using var d = new TempDir();
        OperatorAuth.SetPassword(Path.Combine(d.Path, "operator.json"), "a long operator password");
        var auth = new OperatorAuth(new PasswordMonitor(new MasterOptions { DataDir = d.Path, LoopbackIsOperator = true }), new FakeClock());
        var h = new DefaultHttpContext();
        h.Connection.RemoteIpAddress = IPAddress.Loopback;
        Assert.True(auth.IsLoopback(h));
        Assert.True(auth.IsOperator(h));
        Assert.False(auth.SignedIn(h));
        var tok = auth.Login("a long operator password");
        Assert.NotNull(tok);
        h.Request.Headers.Cookie = OperatorAuth.Cookie + "=" + tok;
        Assert.True(auth.SignedIn(h));
    }

    [Fact]
    public void Short_password_refused()
    {
        using var d = new TempDir();
        Assert.Throws<ArgumentException>(() => OperatorAuth.SetPassword(Path.Combine(d.Path, "op.json"), "short"));
    }

    private sealed class PasswordMonitor(MasterOptions options) : IOptionsMonitor<MasterOptions>
    {
        public MasterOptions CurrentValue => options;
        public MasterOptions Get(string? name) => options;
        public IDisposable? OnChange(Action<MasterOptions, string?> listener) => null;
    }
}
