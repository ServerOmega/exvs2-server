using System.Net;
using System.Text;
using System.Text.Json;
using Exvs2.Master.Protocol;
using ServerInfinite.Matchmaking;
using ServerInfinite.MasterList;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using ServerInfinite.PlayerList;
using ServerInfinite.LmRelay;
using WebUIInfinite.Shared.Dto.PlayerList;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-11-20] Region tags (docs/REGIONS.md) and federation F1 publishing to several masters (docs/FEDERATION.md).</summary>
public sealed class RegionF1ServerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("region-f1-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    // ---- region codes ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("na", "NA")]
    [InlineData(" eu ", "EU")]
    [InlineData("TWN", "TWN")]
    [InlineData("US-West", "")]
    [InlineData("<b>", "")]
    [InlineData(null, "")]
    public void Clean_accepts_only_the_fixed_list(string? input, string expected) => Assert.Equal(expected, RegionCodes.Clean(input));

    [Theory]
    [InlineData("America/Los_Angeles", "NA")]
    [InlineData("Europe/Paris", "EU")]
    [InlineData("Europe/Moscow", "RU")]
    [InlineData("Asia/Tokyo", "JP")]
    [InlineData("Asia/Hong_Kong", "HK")]
    [InlineData("Asia/Taipei", "TWN")]
    [InlineData("Asia/Seoul", "KR")]
    [InlineData("Australia/Sydney", "AUS")]
    [InlineData("America/Sao_Paulo", "SA")]
    [InlineData("Pacific Standard Time", "NA")]   // Windows id
    [InlineData("UTC", "")]
    [InlineData("Etc/UTC", "")]
    [InlineData("", "")]
    public void Time_zone_guess(string zone, string expected) => Assert.Equal(expected, RegionCodes.FromTimeZone(zone));

    [Theory]
    [InlineData("US", "NA")]
    [InlineData("fr", "EU")]
    [InlineData("JP", "JP")]
    [InlineData("BR", "SA")]
    [InlineData("ZZ", "")]
    public void Country_map(string iso, string expected) => Assert.Equal(expected, RegionCodes.FromCountry(iso));

    [Fact]
    public void Every_code_is_short_upper_and_unique()
    {
        Assert.Equal(RegionCodes.All.Count, RegionCodes.All.Select(r => r.Code).Distinct().Count());
        Assert.All(RegionCodes.All, r => Assert.Matches("^[A-Z]{2,4}$", r.Code));
    }

    // ---- suggestion -------------------------------------------------------------------------------------

    [Fact]
    public void Suggestion_prefers_the_room_time_zone_then_the_system_one()
    {
        var cfg = new CardServerConfig();
        cfg.CustomRooms.TimeZone = "Europe/Paris";
        Assert.Equal(new RegionSuggest.Suggestion("EU", "roomTimeZone", "Europe/Paris"), RegionSuggest.Offline(cfg, "America/Los_Angeles"));
        cfg.CustomRooms.TimeZone = "";
        Assert.Equal("NA", RegionSuggest.Offline(cfg, "America/Los_Angeles").Code);
        Assert.Equal("systemTimeZone", RegionSuggest.Offline(cfg, "America/Los_Angeles").Source);
        Assert.Equal(new RegionSuggest.Suggestion("", "none", null), RegionSuggest.Offline(cfg, "UTC"));
    }

    [Theory]
    [InlineData("US\n", "US")]
    [InlineData("{\"country\":\"fr\"}", "FR")]
    [InlineData("{\"countryCode\":\"JP\"}", "JP")]
    [InlineData("{\"ip\":\"x\"}", null)]
    [InlineData("<html>", null)]
    public void Lookup_reply_parsing(string body, string? expected) => Assert.Equal(expected, RegionSuggest.ParseCountry(body));

    private sealed class Answer(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public Uri? Seen;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Seen = req.RequestUri;
            if (status == 0) throw new HttpRequestException("down");
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public async Task Lookup_maps_the_country_and_falls_back_on_failure()
    {
        var ok = new Answer(HttpStatusCode.OK, "DE");
        Assert.Equal(("EU", "DE", (string?)null), await RegionSuggest.LookupAsync(new HttpClient(ok), "", default));
        Assert.Equal("https://ipinfo.io/country", ok.Seen!.ToString());   // only this server's own request; no query, nothing about players
        var down = await RegionSuggest.LookupAsync(new HttpClient(new Answer(0, "")), null, default);
        Assert.Equal("", down.Code);
        Assert.Contains("reach", down.Error);
        var bad = await RegionSuggest.LookupAsync(new HttpClient(new Answer(HttpStatusCode.OK, "")), "http://plain.example/country", default);
        Assert.Contains("https", bad.Error);
        var err = await RegionSuggest.LookupAsync(new HttpClient(new Answer(HttpStatusCode.TooManyRequests, "")), null, default);
        Assert.Contains("429", err.Error);
    }

    // ---- /players --------------------------------------------------------------------------------------

    [Fact]
    public async Task Players_reply_keeps_server_region_on_the_list_not_on_auto_rows()
    {
        var store = new PlayerPresenceStore();
        await new InProcessPresenceClient(store, () => 5).SendAsync(new PresenceReport { PilotId = 9, Name = "Gale" });
        var none = store.Build(new Matchmaker.StatusCounts(1, 0, 0, 0), Array.Empty<LiveCabinet>(), 5, 90, 200, "t", 5, DateTime.UtcNow);
        Assert.Null(none.Region);
        Assert.Null(none.Players[0].Region);
        Assert.DoesNotContain("\"region\"", JsonSerializer.Serialize(none));   // older shape when unset
        var region = "eu";
        store.RegionCode = () => region;
        var eu = store.Build(new Matchmaker.StatusCounts(1, 0, 0, 0), Array.Empty<LiveCabinet>(), 5, 90, 200, "t", 5, DateTime.UtcNow);
        Assert.Equal("EU", eu.Region);              // list-level is still the server's tag (via)
        Assert.Null(eu.Players[0].Region);          // Auto/empty + no GeoIP: no chip, not inherited EU
        await new InProcessPresenceClient(store, () => 6).SendAsync(new PresenceReport { PilotId = 10, Name = "Amuro", Region = "JP" });
        var mixed = store.Build(new Matchmaker.StatusCounts(1, 0, 0, 0), Array.Empty<LiveCabinet>(), 6, 90, 200, "t", 5, DateTime.UtcNow);
        Assert.Equal("EU", mixed.Region);
        Assert.Null(Assert.Single(mixed.Players, p => p.Name == "Gale").Region);
        Assert.Equal("JP", Assert.Single(mixed.Players, p => p.Name == "Amuro").Region); // own chosen region is kept
        region = "Mars";
        Assert.Null(store.Build(new Matchmaker.StatusCounts(1, 0, 0, 0), Array.Empty<LiveCabinet>(), 6, 90, 200, "t", 5, DateTime.UtcNow).Region);
    }

    // ---- F1: several masters ---------------------------------------------------------------------------

    private static readonly Dictionary<string, (string Id, byte[] Key)> Creds = new()
    {
        ["m1.example.net"] = ("srv-1111111111", Enumerable.Repeat((byte)1, 32).ToArray()),
        ["m2.example.net"] = ("srv-2222222222", Enumerable.Repeat((byte)2, 32).ToArray()),
        ["m3.example.net"] = ("srv-3333333333", Enumerable.Repeat((byte)3, 32).ToArray()),
    };

    /// <summary>Several masters behind one handler: each checks its own key.</summary>
    private sealed class Masters : HttpMessageHandler
    {
        public readonly List<(string Host, string Path, bool SignatureOk, string Body)> Calls = new();
        public readonly HashSet<string> Down = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var host = req.RequestUri!.Host;
            if (Down.Contains(host)) throw new HttpRequestException(HttpRequestError.ConnectionError, $"Connection refused ({host}:443)");
            var body = req.Content is null ? Array.Empty<byte>() : await req.Content.ReadAsByteArrayAsync(ct);
            var (id, key) = Creds[host];
            var h = req.Headers;
            var ok = h.GetValues(MasterSigning.HeaderServer).Single() == id
                && MasterSigning.Verify(key, "POST", req.RequestUri.AbsolutePath, long.Parse(h.GetValues(MasterSigning.HeaderTimestamp).Single()),
                    h.GetValues(MasterSigning.HeaderNonce).Single(), body, h.GetValues(MasterSigning.HeaderSignature).Single());
            lock (Calls) Calls.Add((host, req.RequestUri.AbsolutePath, ok, Encoding.UTF8.GetString(body)));
            var reply = new HeartbeatReply { Ok = ok, ServerId = id, Listed = true, HeartbeatSeconds = 20, Error = ok ? null : "bad signature" };
            return new HttpResponseMessage(ok ? HttpStatusCode.OK : HttpStatusCode.Unauthorized)
                { Content = new StringContent(JsonSerializer.Serialize(reply), Encoding.UTF8, "application/json") };
        }
    }

    private void Key(string file, string host) =>
        File.WriteAllText(Path.Combine(_dir, file), Creds[host].Id + ":" + MasterSigning.Base64Url(Creds[host].Key) + "\n");

    private (MasterPublisherTests.FakeSource Src, Masters M, MasterPublisher P) Setup(MasterServerConfigurations m)
    {
        var src = new MasterPublisherTests.FakeSource();
        src.Cfg.MasterServer = m;
        src.Cfg.RegionCode = "NA";
        var masters = new Masters();
        return (src, masters, new MasterPublisher(src, new HttpClient(masters), _dir));
    }

    [Fact]
    public void Targets_old_url_first_then_urls_with_their_key_files_deduped()
    {
        var t = MasterPublisher.Targets(new MasterServerConfigurations
        {
            Url = "https://m1.example.net/", KeyFile = "master_server.key",
            Urls = new() { "https://M1.example.net", "https://m2.example.net", "ftp://bad", "https://m3.example.net" },
            KeyFiles = new() { "", "", "", "third.key" },
        });
        Assert.Equal(new[] { "https://m1.example.net", "https://m2.example.net", "https://m3.example.net" }, t.Select(x => x.Url));
        Assert.Equal(new[] { "master_server.key", "master_server.2.key", "third.key" }, t.Select(x => x.KeyFile));
        // Only Urls (no old Url): the first keeps KeyFile, so a one-master setup moved into Urls keeps working.
        var only = MasterPublisher.Targets(new MasterServerConfigurations { Urls = new() { "https://m2.example.net" }, KeyFile = "mine.key" });
        Assert.Equal("mine.key", Assert.Single(only).KeyFile);
        // Old single-Url config is unchanged.
        Assert.Equal("master_server.key", Assert.Single(MasterPublisher.Targets(new MasterServerConfigurations { Url = "https://m1.example.net" })).KeyFile);
    }

    [Fact]
    public async Task Heartbeats_go_to_every_master_with_its_own_key_and_carry_region_and_caps()
    {
        Key("master_server.key", "m1.example.net");
        Key("master_server.2.key", "m2.example.net");
        Key("master_server.3.key", "m3.example.net");
        var (_, masters, p) = Setup(new MasterServerConfigurations
        {
            Enabled = true, Url = "https://m1.example.net", PublicEndpoint = "http://mm.example.net:28080",
            Urls = new() { "https://m2.example.net", "https://m3.example.net" },
        });
        await p.RunOnce(default);
        Assert.Equal(3, masters.Calls.Count);
        Assert.All(masters.Calls, c => Assert.True(c.SignatureOk));
        Assert.Equal(new[] { "m1.example.net", "m2.example.net", "m3.example.net" }, masters.Calls.Select(c => c.Host).OrderBy(x => x));
        var hb = JsonSerializer.Deserialize<HeartbeatRequest>(masters.Calls[0].Body)!;
        Assert.Equal("NA", hb.RegionCode);
        Assert.Contains(FedCaps.MultiMaster, hb.Caps!);
        var st = p.Current;
        Assert.Equal("ok", st.Phase);
        Assert.Equal(3, st.Masters.Count);
        Assert.All(st.Masters, m => Assert.Equal("ok", m.Phase));
    }

    [Fact]
    public async Task One_master_down_does_not_stop_the_others_and_is_shown()
    {
        Key("master_server.key", "m1.example.net");
        Key("master_server.2.key", "m2.example.net");
        var (_, masters, p) = Setup(new MasterServerConfigurations
        {
            Enabled = true, Url = "https://m1.example.net", PublicEndpoint = "http://mm.example.net:28080", Urls = new() { "https://m2.example.net" },
        });
        masters.Down.Add("m1.example.net");
        await p.RunOnce(default);
        Assert.Single(masters.Calls);
        Assert.Equal("m2.example.net", masters.Calls[0].Host);
        var st = p.Current;
        Assert.Equal("error", st.Phase);                     // the first master's state stays on top (older UI)
        Assert.Equal("ok", st.Masters.Single(m => m.Url!.Contains("m2")).Phase);
        Assert.Contains("reach", st.Masters.Single(m => m.Url!.Contains("m1")).LastError);
        Assert.Contains("connection refused", st.Masters.Single(m => m.Url!.Contains("m1")).LastError);
        Assert.DoesNotContain("example.net", st.Masters.Single(m => m.Url!.Contains("m1")).LastError);   // Settings masks addresses
    }

    [Fact]
    public async Task Missing_key_for_an_extra_master_skips_only_that_one()
    {
        Key("master_server.key", "m1.example.net");
        var (_, masters, p) = Setup(new MasterServerConfigurations
        {
            Enabled = true, Url = "https://m1.example.net", PublicEndpoint = "http://mm.example.net:28080", Urls = new() { "https://m2.example.net" },
        });
        await p.RunOnce(default);
        Assert.Equal("m1.example.net", Assert.Single(masters.Calls).Host);
        Assert.Equal("incomplete", p.Current.Masters.Single(m => m.Url!.Contains("m2")).Phase);
    }

    [Fact]
    public async Task Removing_a_master_or_switching_off_deregisters_from_each()
    {
        Key("master_server.key", "m1.example.net");
        Key("master_server.2.key", "m2.example.net");
        var cfg = new MasterServerConfigurations
        {
            Enabled = true, Url = "https://m1.example.net", PublicEndpoint = "http://mm.example.net:28080", Urls = new() { "https://m2.example.net" },
        };
        var (src, masters, p) = Setup(cfg);
        await p.RunOnce(default);
        masters.Calls.Clear();
        cfg.Urls = null;
        await p.RunOnce(default);
        Assert.Contains(masters.Calls, c => c.Host == "m2.example.net" && c.Path == MasterSigning.DeregisterPath);
        Assert.Contains(masters.Calls, c => c.Host == "m1.example.net" && c.Path == MasterSigning.HeartbeatPath);
        Assert.Empty(p.Current.Masters);                     // one master again: the old single view
        masters.Calls.Clear();
        cfg.Urls = new() { "https://m2.example.net" };
        await p.RunOnce(default);
        masters.Calls.Clear();
        cfg.Enabled = false;
        await p.RunOnce(default);
        Assert.Equal(new[] { "m1.example.net", "m2.example.net" }, masters.Calls.Where(c => c.Path == MasterSigning.DeregisterPath).Select(c => c.Host).OrderBy(x => x));
        Assert.Equal("off", p.Current.Phase);
    }

    [Fact]
    public void Old_server_json_without_urls_still_binds()
    {
        var cfg = ServerJsonStore.Bind("{\"" + CardServerConfig.CARD_SERVER_SECTION + "\":{\"ServerName\":\"x\",\"MasterServer\":{\"Enabled\":true,\"Url\":\"https://m1.example.net\",\"KeyFile\":\"master_server.key\"}}}")!;
        Assert.Null(cfg.MasterServer.Urls);
        Assert.Equal("", cfg.RegionCode);
        Assert.Single(MasterPublisher.Targets(cfg.MasterServer));
    }
}
