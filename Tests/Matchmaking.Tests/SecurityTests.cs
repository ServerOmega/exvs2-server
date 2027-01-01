using System.Net;
using System.Text.Json;
using nue.protocol.mms;
using ServerInfinite.Lobbies;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

// Security hardening 2026-11-15: source filtering, /tag shared secret, rate limits, log masking, partner-code expiry,
// /match node-to-source binding. All test data is fake (documentation IP ranges, made-up codes).
public class SecurityTests
{
    private static IPAddress Ip(string s) => IPAddress.Parse(s);

    // ---- LAN-only / public matchmaker source filter ----

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("10.10.0.2", true)]          // N2N overlay on the PC
    [InlineData("172.20.1.5", true)]
    [InlineData("192.168.1.73", true)]       // a cabinet client IP
    [InlineData("169.254.41.97", true)]      // N2N-LM link-local
    [InlineData("::ffff:192.168.1.69", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd00::5", true)]
    [InlineData("203.0.113.9", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("172.32.0.1", false)]        // just outside 172.16/12
    [InlineData("100.64.1.1", false)]        // CGNAT / Tailscale: not LAN unless configured
    [InlineData("2001:db8::1", false)]
    public void IsLanCoversLoopbackPrivateAndLinkLocalOnly(string ip, bool lan) =>
        Assert.Equal(lan, NetworkAccess.IsLan(Ip(ip)));

    [Fact]
    public void ExtraAllowedCidrsExtendTheLan()
    {
        var extra = NetworkAccess.ParseCidrs("100.64.0.0/10, 26.0.0.0/8 bogus");
        Assert.Equal(2, extra.Count);
        Assert.True(NetworkAccess.IsLan(Ip("100.64.1.1"), extra));
        Assert.True(NetworkAccess.IsLan(Ip("26.1.2.3"), extra));
        Assert.False(NetworkAccess.IsLan(Ip("27.1.2.3"), extra));
    }

    [Theory]
    [InlineData("/ui/card/getAll")]
    [InlineData("/")]
    [InlineData("/index.html")]
    [InlineData("/_framework/blazor.webassembly.js")]
    [InlineData("/sys/servlet/PowerOn")]
    [InlineData("/game")]
    [InlineData("/match")]
    [InlineData("/tag/invites")]
    public void LanOnlyRefusesEveryPathFromTheInternetButServesTheLan(string path)
    {
        Assert.False(NetworkAccess.IsAllowed(AccessMode.LanOnly, path, Ip("203.0.113.9")));
        Assert.True(NetworkAccess.IsAllowed(AccessMode.LanOnly, path, Ip("192.168.1.72")));
        Assert.True(NetworkAccess.IsAllowed(AccessMode.LanOnly, path, Ip("127.0.0.1")));
    }

    [Theory]
    [InlineData("/match", true)]
    [InlineData("/mms", true)]
    [InlineData("/MATCH", true)]
    [InlineData("/tag", true)]
    [InlineData("/tag/invites/for/1000001", true)]
    [InlineData("/tag/register", true)]
    [InlineData("/matchx", false)]
    [InlineData("/tagged", false)]
    [InlineData("/ui/card/getAll", false)]
    [InlineData("/ui/team/getTeams/x/y", false)]
    [InlineData("/", false)]
    [InlineData("/index.html", false)]
    [InlineData("/swagger/index.html", false)]
    [InlineData("/sys/servlet/PowerOn", false)]
    [InlineData("/game", false)]
    [InlineData("/moderation", false)]
    [InlineData("/moderation/v1", false)]
    [InlineData("/ui/operator/moderation", false)]
    public void PublicMatchmakerExposesOnlyMatchAndTagToTheInternet(string path, bool allowed)
    {
        Assert.Equal(allowed, NetworkAccess.IsAllowed(AccessMode.PublicMatchmaker, path, Ip("198.51.100.20")));
        Assert.True(NetworkAccess.IsAllowed(AccessMode.PublicMatchmaker, path, Ip("127.0.0.1")));   // ssh tunnel / local admin
    }

    [Theory]
    [InlineData("/moderation/v1/check", "POST", true)]
    [InlineData("/moderation/v1/check/", "POST", true)]
    [InlineData("/MODERATION/V1/CHECK", "post", true)]
    [InlineData("/moderation/v1/check", "GET", false)]
    [InlineData("/moderation/v1/check", "PUT", false)]
    [InlineData("/moderation/v1/check/x", "POST", false)]
    [InlineData("/moderation/v1", "POST", false)]
    [InlineData("/moderation", "POST", false)]
    public void PublicMatchmakerAllowsOnlyPostToTheBanCheck(string path, string method, bool allowed)
    {
        var internet = Ip("198.51.100.20");
        Assert.Equal(allowed, NetworkAccess.IsAllowed(AccessMode.PublicMatchmaker, path, internet, method: method));
        Assert.False(NetworkAccess.IsAllowed(AccessMode.LanOnly, path, internet, method: method));
        Assert.True(NetworkAccess.IsAllowed(AccessMode.PublicMatchmaker, path, Ip("127.0.0.1"), method: method));
        Assert.True(NetworkAccess.IsAllowed(AccessMode.Open, path, internet, method: method));
    }

    [Fact]
    public void OpenModeAndModeParsing()
    {
        Assert.True(NetworkAccess.IsAllowed(AccessMode.Open, "/ui/card/getAll", Ip("203.0.113.9")));
        Assert.Equal(AccessMode.LanOnly, NetworkAccess.ParseMode(""));
        Assert.Equal(AccessMode.LanOnly, NetworkAccess.ParseMode("typo"));
        Assert.Equal(AccessMode.PublicMatchmaker, NetworkAccess.ParseMode("publicmatchmaker"));
        Assert.Equal(AccessMode.Open, NetworkAccess.ParseMode("Open"));
        Assert.Equal("LanOnly", new SecurityConfigurations().AccessMode);   // safe default for a card server
    }

    // ---- /tag shared secret ----

    [Fact]
    public void TagSecretIsRequiredFromEverySourceWhenConfigured()
    {
        const string secret = "unit-test-secret-not-real-0123456789";
        Assert.False(NetworkAccess.TagAuthorized(secret, null, Ip("198.51.100.20")));
        Assert.False(NetworkAccess.TagAuthorized(secret, "", Ip("198.51.100.20")));
        Assert.False(NetworkAccess.TagAuthorized(secret, "wrong", Ip("198.51.100.20")));
        Assert.False(NetworkAccess.TagAuthorized(secret, secret + "x", Ip("127.0.0.1")));   // LAN needs it too
        Assert.True(NetworkAccess.TagAuthorized(secret, secret, Ip("198.51.100.20")));
    }

    [Fact]
    public void WithoutASecretTagIsLanOnly()
    {
        Assert.True(NetworkAccess.TagAuthorized("", null, Ip("127.0.0.1")));
        Assert.True(NetworkAccess.TagAuthorized(null, null, Ip("192.168.1.69")));
        Assert.False(NetworkAccess.TagAuthorized("", "anything", Ip("198.51.100.20")));
    }

    [Fact]
    public void SecretEqualsIsExactAndRejectsEmpty()
    {
        Assert.True(NetworkAccess.SecretEquals("abc", "abc"));
        Assert.False(NetworkAccess.SecretEquals("abc", "ABC"));
        Assert.False(NetworkAccess.SecretEquals("", ""));
        Assert.False(NetworkAccess.SecretEquals("abc", null));
    }

    [Fact]
    public void TagSecretIsNeverInTheStartupConfigDump()
    {
        var cfg = new OnlineTagConfigurations { TagSecret = "unit-test-secret-not-real" };
        var json = JsonSerializer.Serialize(cfg);
        Assert.DoesNotContain("unit-test-secret-not-real", json);
        Assert.DoesNotContain("TagSecret", json);
    }

    // ---- rate limits ----

    [Fact]
    public void RateLimiterAllowsTheBurstThenRefusesUntilTokensRefill()
    {
        var rl = new IpRateLimiter(perMinute: 60, burst: 5);   // 1 token / s
        for (var i = 0; i < 5; i++) Assert.True(rl.TryAcquire("198.51.100.20", 0));
        Assert.False(rl.TryAcquire("198.51.100.20", 0));
        Assert.True(rl.TryAcquire("198.51.100.21", 0));                 // other sources have their own bucket
        Assert.False(rl.TryAcquire("198.51.100.20", 0.5));
        Assert.True(rl.TryAcquire("198.51.100.20", 1.6));
        Assert.True(new IpRateLimiter(0, 1).TryAcquire("x", 0));        // 0 = off
    }

    [Fact]
    public void DefaultMatchLimitNeverThrottlesSixteenCabinetsBehindOneNat()
    {
        var s = new SecurityConfigurations();
        var rl = new IpRateLimiter(s.MatchRequestsPerMinute, s.MatchBurst);
        // 16 cabinets on one public IP: each IssueNodeId + Entry at once, then CheckMatching every 3 s for 10 minutes,
        // plus a burst of post-match requests every 60 s.
        for (var c = 0; c < 16 * 3; c++) Assert.True(rl.TryAcquire("203.0.113.50", 0));
        for (var t = 0.0; t < 600; t += 3)
        {
            for (var c = 0; c < 16; c++) Assert.True(rl.TryAcquire("203.0.113.50", t + c * 0.01));
            if ((int)t % 60 == 0)
                for (var c = 0; c < 16 * 4; c++) Assert.True(rl.TryAcquire("203.0.113.50", t + 0.5));
        }
    }

    [Fact]
    public void DefaultModerationCheckLimitLetsAShopPollAndStopsAGuessingLoop()
    {
        var s = new SecurityConfigurations();
        Assert.Equal(600, s.ModerationCheckRequestsPerMinute);
        Assert.Equal(80, s.ModerationCheckBurst);
        var rl = new IpRateLimiter(s.ModerationCheckRequestsPerMinute, s.ModerationCheckBurst);
        // 16 cabinets, each doing an address check plus one card, every 15 s for 10 minutes
        for (var t = 0.0; t < 600; t += 15)
            for (var c = 0; c < 16 * 2; c++)
                Assert.True(rl.TryAcquire("203.0.113.70", t + c * 0.01));
        var ok = 0;
        for (var i = 0; i < 10_000; i++) if (rl.TryAcquire("203.0.113.71", i * 0.006)) ok++;
        Assert.InRange(ok, 1, s.ModerationCheckBurst + s.ModerationCheckRequestsPerMinute + 1);
    }

    [Fact]
    public void DefaultTagLimitStopsCodeGuessingButNotNormalUse()
    {
        var s = new SecurityConfigurations();
        var rl = new IpRateLimiter(s.TagRequestsPerMinute, s.TagBurst);
        // normal: 4 cabinets load cards (ForPilot + register) and a Teams tab refresh, all at once
        for (var i = 0; i < 12; i++) Assert.True(rl.TryAcquire("203.0.113.60", 0));
        // a guessing loop: 10 000 joins in one minute is cut to roughly burst + rate
        var ok = 0;
        for (var i = 0; i < 10_000; i++) if (rl.TryAcquire("203.0.113.61", i * 0.006)) ok++;
        Assert.InRange(ok, 1, s.TagBurst + s.TagRequestsPerMinute + 1);
    }

    [Fact]
    public void RateLimiterPrunesIdleSources()
    {
        var rl = new IpRateLimiter(60, 5);
        for (var i = 0; i < 1000; i++) rl.TryAcquire($"198.51.{i / 256}.{i % 256}", 0);
        Assert.Equal(1000, rl.Count);
        rl.TryAcquire("198.51.100.1", 3600);
        Assert.Equal(1, rl.Count);
    }

    // ---- log masking ----

    [Fact]
    public void LogsMaskPublicIpsAndPartnerCodesButKeepLanIps()
    {
        var line = "NET entry node=12 src=203.0.113.77 local=192.168.1.73:50000 global=198.51.100.5:41000 " +
                   "entry world5 nodes=[12] tag=ABCD2345,EFGH6789 HTTP POST /tag/invites/WXYZ2345/settings";
        var m = LogMask.MaskNetwork(line);
        Assert.DoesNotContain("203.0.113.77", m);
        Assert.DoesNotContain("198.51.100.5", m);
        Assert.Contains("203.0.x.x", m);
        Assert.Contains("198.51.x.x:41000", m);
        Assert.Contains("192.168.1.73:50000", m);
        Assert.DoesNotContain("ABCD2345", m);
        Assert.DoesNotContain("EFGH6789", m);
        Assert.DoesNotContain("WXYZ2345", m);
        Assert.Contains("tag=AB******,EF******", m);
        Assert.Contains("/tag/invites/WX******/settings", m);
        Assert.Equal("version 1.2.300.4", LogMask.MaskNetwork("version 1.2.300.4"));   // not an IP
        Assert.Equal("127.0.0.1", NetworkAccess.MaskIp("127.0.0.1"));
        Assert.Equal("2001:db8::x", NetworkAccess.MaskIp("2001:db8::1"));
        Assert.Equal("AB******", TagInviteStore.MaskCode("ABCD2345"));
    }

    [Fact]
    public void MatchmakerEntryLogShowsOnlyMaskedTagCodes()
    {
        var log = new List<string>();
        var store = new TagInviteStore();
        var code = store.Create(1_000_001, "A");
        store.Join(code, 2_000_001, "B");
        var mm = new Matchmaker(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, Invites = store, Log = log.Add, Warn = log.Add
        };
        mm.RegisterTagSearch(1_000_001, new[] { code });
        mm.Entry(TagEntry(901, "S1", 1_000_001), 0, "203.0.113.9");
        Assert.Contains(log, l => l.Contains("tag=" + TagInviteStore.MaskCode(code)));
        Assert.DoesNotContain(log, l => l.Contains(code));
    }

    // ---- partner-code expiry ----

    [Fact]
    public void OpenCodesExpireAfterSevenDaysUnusedAndRecreatingRefreshesThem()
    {
        var now = new DateTime(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);
        var store = new TagInviteStore { UtcNow = () => now };
        var code = store.Create(1_000_001, "A");
        now = now.AddDays(6);
        Assert.Equal(code, store.Create(1_000_001, "A"));      // shown again = used
        now = now.AddDays(6.9);
        Assert.NotNull(store.Get(code));
        now = now.AddDays(0.2);                                 // > 7 days since last shown
        Assert.Null(store.Get(code));
        Assert.Throws<InvalidOperationException>(() => store.Join(code, 2_000_001, "B"));
        Assert.NotEqual(code, store.Create(1_000_001, "A"));    // a fresh code
    }

    [Fact]
    public void LoadCardDoesNotKeepAnUnjoinedCodeAlive()
    {
        var now = new DateTime(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);
        var store = new TagInviteStore { UtcNow = () => now };
        var code = store.Create(1_000_001, "A");
        for (var d = 0; d < 8; d++) { now = now.AddDays(1); store.ForPilot(1_000_001); }
        Assert.Null(store.Get(code));
    }

    [Fact]
    public void JoinedTeamsStayWhileUsedAndExpireAfterTheIdleLimit()
    {
        var now = new DateTime(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);
        var store = new TagInviteStore { UtcNow = () => now };
        var code = store.Create(1_000_001, "A");
        store.Join(code, 2_000_001, "B");
        store.RegisterSearch(1_000_001, new[] { code });
        for (var d = 0; d < 20; d++) { now = now.AddDays(30); store.ForPilot(2_000_001); }   // played monthly
        Assert.NotNull(store.Get(code));
        Assert.Equal(new[] { code }, store.CodesForAm(1_000_001));
        now = now.AddDays(91);
        Assert.Null(store.Get(code));
        Assert.Empty(store.CodesForAm(1_000_001));               // registration pruned with it
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void ExpiryIsConfigurableAndZeroMeansNever()
    {
        var now = new DateTime(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);
        var store = new TagInviteStore { UtcNow = () => now, OpenCodeTtl = TimeSpan.FromHours(1), JoinedCodeTtl = null };
        var open = store.Create(1_000_001, "A");
        var team = store.Create(3_000_001, "C");
        store.Join(team, 4_000_001, "D");
        now = now.AddHours(2);
        Assert.Null(store.Get(open));
        now = now.AddDays(3650);
        Assert.NotNull(store.Get(team));
        var defaults = new OnlineTagConfigurations();
        Assert.Equal(7, defaults.OpenCodeExpiryDays);
        Assert.Equal(90, defaults.JoinedCodeExpiryDays);
    }

    [Fact]
    public void ExpiredCodesAreDroppedFromThePersistedFile()
    {
        var path = Path.Combine(Path.GetTempPath(), "tag-invites-sec-" + Guid.NewGuid().ToString("n") + ".json");
        try
        {
            var now = new DateTime(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);
            var store = new TagInviteStore(path) { UtcNow = () => now };
            var code = store.Create(1_000_001, "A");
            Assert.Contains(code, File.ReadAllText(path));
            now = now.AddDays(8);
            Assert.Equal(0, store.Count);
            Assert.DoesNotContain(code, File.ReadAllText(path));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void RegisterSearchKeepsOnlyCodesThisPilotCreatedOrJoined()
    {
        var store = new TagInviteStore();
        var mine = store.Create(1_000_001, "A");
        store.Join(mine, 2_000_001, "B");
        var other = store.Create(3_000_001, "C");
        store.Join(other, 4_000_001, "D");
        var accepted = store.RegisterSearch(1_000_001, new[] { mine, other, "ZZZZ9999" });
        Assert.Equal(new[] { mine }, accepted);
        Assert.Equal(new[] { mine }, store.CodesForAm(1_000_001));
        Assert.Empty(store.RegisterSearch(5_000_001, new[] { mine }));   // a stranger with a leaked code
        Assert.Empty(store.CodesForAm(5_000_001));
    }

    [Fact]
    public void NewCodesAreUniqueAndUseTheReadableAlphabet()
    {
        var store = new TagInviteStore();
        var codes = Enumerable.Range(1, 500).Select(i => store.Create((uint)(1_000_000 + i), "P")).ToList();
        Assert.Equal(codes.Count, codes.Distinct().Count());
        Assert.All(codes, c => Assert.Matches("^[2-9A-HJ-NP-Z]{8}$", c));
    }

    // ---- /match: CheckMatching / CancelMatching bound to the entry's source IP ----

    private static Request.EntryMatching TagEntry(uint node, string serial, uint am, uint world = Matchmaker.OnlineTagWorld)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = serial, LocId = "L" + serial, PrefCode = 13, GlobalIpaddress = "",
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = c, MatchingTimeout = 150, Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 3, parameter = 0 });
        return e;
    }

    private static Matchmaker Bound(List<string>? log = null) =>
        new(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, BindNodesToSource = true, NoCpuPartner = true, Log = log == null ? null : log.Add,
            Warn = log == null ? null : log.Add
        };

    [Fact]
    public void AStrangerCannotCancelSomeoneElsesSearch()
    {
        var log = new List<string>();
        var mm = Bound(log);
        Assert.Equal(ErrorCode.Success, mm.Entry(TagEntry(701, "A", 11, world: 23), 0, "203.0.113.10"));
        mm.Cancel(701, 1, 1, "198.51.100.99");                       // guessed node id, other source
        var still = mm.Check(701, 2, "203.0.113.10");
        Assert.Equal(ErrorCode.Success, still.Code);                 // still waiting, not cancelled
        Assert.Contains(log, l => l.StartsWith("SRC-WARN cancel for node=701"));
        mm.Cancel(701, 3, 1, "203.0.113.10");                        // its own cancel works
        Assert.NotEqual(ErrorCode.Success, mm.Check(701, 4, "203.0.113.10").Code);
    }

    [Fact]
    public void AStrangerCannotReadSomeoneElsesRoomRoster()
    {
        var mm = Bound();
        mm.Entry(TagEntry(711, "A", 11, world: 20), 0, "203.0.113.10");   // Fes 1on1: 2 humans make a room
        mm.Entry(TagEntry(712, "B", 12, world: 20), 0, "198.51.100.20");
        var spy = mm.Check(711, 1, "192.0.2.66");
        Assert.Equal(ErrorCode.ErrMatchNoentry, spy.Code);
        Assert.Null(spy.Room);
        var own = mm.Check(711, 1, "203.0.113.10");
        Assert.NotNull(own.Room);
        Assert.Equal(2, own.Room!.Clients.Count);
        Assert.NotNull(mm.Check(712, 1, "198.51.100.20").Room);
    }

    [Fact]
    public void CabinetsBehindOneNatAndUnrecordedNodesStillWork()
    {
        var mm = Bound();
        // four cabinets of one shop share a public IP
        for (uint n = 721; n <= 724; n++) mm.Entry(TagEntry(n, "S" + n, n, world: 23), 0, "203.0.113.30");
        var r = mm.Check(721, 1, "203.0.113.30");
        Assert.NotNull(r.Room);
        for (uint n = 722; n <= 724; n++) Assert.Same(r.Room, mm.Check(n, 1, "203.0.113.30").Room);
        // binding off (default in the class) = old behaviour
        var open = new Matchmaker(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1) { StaleAfter = 1e6 };
        open.Entry(TagEntry(731, "X", 31, world: 23), 0, "203.0.113.10");
        open.Cancel(731, 1, 1, "198.51.100.99");
        Assert.NotEqual(ErrorCode.Success, open.Check(731, 2, "203.0.113.10").Code);
        Assert.True(new SecurityConfigurations().BindMatchNodesToSourceIp);
    }
}
