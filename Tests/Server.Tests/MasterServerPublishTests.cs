using System.Net;
using System.Text;
using System.Text.Json;
using Exvs2.Master.Protocol;
using ServerInfinite.Matchmaking;
using ServerInfinite.MasterList;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using WebUIInfinite.Shared.Dto.Request;
using Xunit;

namespace Server.Tests;

/// <summary>exvs2-lobbies 2026-11-19: opt-in master server publishing (docs/MASTER-SERVER.md).</summary>
public sealed class MasterPublisherTests : IDisposable
{
    private const string Id = "srv-0a1b2c3d4e";
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static string Credential => Id + ":" + MasterSigning.Base64Url(Key);

    private readonly string _dir = Directory.CreateTempSubdirectory("master-pub-").FullName;
    private readonly FakeSource _src = new();
    private readonly FakeMaster _master = new();
    private readonly DateTime _now = DateTime.UtcNow;

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    internal sealed class FakeSource : IMasterHeartbeatSource
    {
        public CardServerConfig Cfg = new() { ServerName = "Home LA" };
        public List<LmSummary> Lms = new() { new LmSummary { Id = "main", Name = "Main", MaxCabs = 8 } };
        public CardServerConfig Config() => Cfg;
        public MatchmakerStatusReply Status() => new("exvs2-matchmaking", "0.7.0+abc1234", 6, 2, 4, 1, DateTime.UtcNow, 5, "boot1");
        public IReadOnlyList<LmSummary> PublicLms() => Lms;
        public ConnFilterInfo? Filter;
        public ConnFilterInfo? ConnFilter() => Filter;
    }

    /// <summary>Checks the signature like the master does and answers like it.</summary>
    internal sealed class FakeMaster : HttpMessageHandler
    {
        public readonly List<(string Path, string Body, bool SignatureOk)> Calls = new();
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string? Error;
        public int AskSeconds = 20;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var body = req.Content is null ? Array.Empty<byte>() : await req.Content.ReadAsByteArrayAsync(ct);
            var h = req.Headers;
            var ok = h.GetValues(MasterSigning.HeaderServer).Single() == Id
                && MasterSigning.Verify(Key, req.Method.Method, req.RequestUri!.AbsolutePath, long.Parse(h.GetValues(MasterSigning.HeaderTimestamp).Single()),
                    h.GetValues(MasterSigning.HeaderNonce).Single(), body, h.GetValues(MasterSigning.HeaderSignature).Single());
            Calls.Add((req.RequestUri!.AbsolutePath, Encoding.UTF8.GetString(body), ok));
            var reply = new HeartbeatReply { Ok = Status == HttpStatusCode.OK, ServerId = Id, Listed = true, HeartbeatSeconds = AskSeconds, Error = Error,
                LatestServerVersion = "0.8.0" };
            return new HttpResponseMessage(Status) { Content = new StringContent(JsonSerializer.Serialize(reply), Encoding.UTF8, "application/json") };
        }
    }

    private MasterPublisher Pub() => new(_src, new HttpClient(_master), _dir, utcNow: () => _now);

    private void Configure(bool enabled = true, string endpoint = "http://mm.example.net:28080", bool key = true)
    {
        _src.Cfg.MasterServer = new MasterServerConfigurations { Enabled = enabled, Url = "https://master.example.net/", PublicEndpoint = endpoint, Region = "US-West" };
        if (key) File.WriteAllText(Path.Combine(_dir, "master_server.key"), "# test\n" + Credential + "\n");
    }

    [Fact]
    public async Task Off_by_default_sends_nothing()
    {
        Assert.False(new CardServerConfig().MasterServer.Enabled);
        var p = Pub();
        await p.RunOnce(default);
        Assert.Empty(_master.Calls);
        Assert.Equal("off", p.Current.Phase);
    }

    [Fact]
    public void Shipped_server_json_keeps_publishing_off()
    {
        var cfg = ServerJsonStore.Bind(File.ReadAllText(Path.Combine(ServerJsonStoreTests.RepoRoot(), "Server-Infinite", "Configurations", "server.json")))!;
        Assert.False(cfg.MasterServer.Enabled);
        Assert.Equal("", cfg.MasterServer.Url);
    }

    [Theory]
    [InlineData(true, "", "public address")]
    [InlineData(false, "http://mm.example.net:28080", "key")]
    public async Task Incomplete_settings_send_nothing_and_say_why(bool key, string endpoint, string why)
    {
        Configure(endpoint: endpoint, key: key);
        var p = Pub();
        await p.RunOnce(default);
        Assert.Empty(_master.Calls);
        Assert.Equal("incomplete", p.Current.Phase);
        Assert.Contains(why, p.Current.LastError);
    }

    [Fact]
    public async Task Heartbeat_lists_the_peers_this_server_cross_matches_with_ids_only()
    {
        Configure();
        var p = Pub();
        p.FedLinksSource = () => new[] { "srv1-aaaa", "srv1-bbbb" };
        await p.RunOnce(default);
        var hb = JsonSerializer.Deserialize<HeartbeatRequest>(Assert.Single(_master.Calls).Body)!;
        Assert.Equal(new[] { "srv1-aaaa", "srv1-bbbb" }, hb.FedLinks);
    }

    [Fact]
    public async Task Federation_off_sends_an_empty_link_list_so_the_list_says_own_players_only()
    {
        Configure();
        var p = Pub();
        await p.RunOnce(default);
        var body = Assert.Single(_master.Calls).Body;
        Assert.Contains("\"fedLinks\":[]", body.Replace(" ", ""));
    }

    [Fact]
    public async Task Heartbeat_is_signed_and_carries_totals_only()
    {
        Configure();
        var p = Pub();
        var next = await p.RunOnce(default);
        var call = Assert.Single(_master.Calls);
        Assert.Equal(MasterSigning.HeartbeatPath, call.Path);
        Assert.True(call.SignatureOk);
        var hb = JsonSerializer.Deserialize<HeartbeatRequest>(call.Body)!;
        Assert.Equal("Home LA", hb.Name);          // ServerName when PublicName is empty
        Assert.Equal("US-West", hb.Region);
        Assert.Equal("http://mm.example.net:28080", hb.Endpoint);
        Assert.Equal((6, 2, 4, 1), (hb.Online, hb.Searching, hb.InMatch, hb.Matches));
        Assert.Equal("main", Assert.Single(hb.Lms).Id);
        Assert.Equal("0.7.0+abc1234", hb.Version);
        Assert.Equal(BuildInfo.DefaultGameVersion, hb.GameVersion);
        Assert.True(hb.Listed);
        Assert.DoesNotContain(MasterSigning.Base64Url(Key), call.Body);
        Assert.Equal(20, next);                      // the master's interval
        var st = p.Current;
        Assert.Equal("ok", st.Phase);
        Assert.True(st.Listed);
        Assert.Equal("0.8.0", st.LatestServerVersion);
    }

    [Fact]
    public async Task Heartbeat_carries_connection_filter_policy_but_no_player_link_data()
    {
        // [2026-11-20] policy only: the list can show "wired filter", but no adapter / probe / per-player data is sent
        Configure();
        _src.Filter = new ConnFilterInfo { Enabled = true, VerifiedWired = true, WidenAfterSeconds = 0 };
        await Pub().RunOnce(default);
        var call = Assert.Single(_master.Calls);
        var hb = JsonSerializer.Deserialize<HeartbeatRequest>(call.Body)!;
        Assert.True(hb.ConnFilter!.Enabled);
        Assert.True(hb.ConnFilter.VerifiedWired);
        foreach (var leak in new[] { "jitter", "spike", "loss", "probeSession", "adapter", "wifi", "wired-only", "effective", "pilot" })
            Assert.DoesNotContain(leak, call.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Live_source_reports_the_running_filter_policy()
    {
        var live = new CardServerConfig();
        live.ConnectionFilter.Enabled = true; live.ConnectionFilter.WidenAfterSeconds = 44.6;
        var src = new MasterHeartbeatSource(null!, live, null!, () => null!);
        var cf = src.ConnFilter()!;
        Assert.True(cf.Enabled); Assert.True(cf.VerifiedWired); Assert.Equal(45, cf.WidenAfterSeconds);
        Assert.False(cf.Bars); Assert.Equal(new[] { 60, 120 }, cf.WidenSteps); Assert.True(cf.AllowNeverWiden); Assert.Equal(0, cf.MaxPairRttMs);
        live.ConnectionFilter.Bars.FilterEnabled = true; live.ConnectionFilter.MaxPairRttMs = 240;
        Assert.True(src.ConnFilter()!.Bars); Assert.Equal(240, src.ConnFilter()!.MaxPairRttMs);
        live.ConnectionFilter.Probe.Enabled = false;
        Assert.False(src.ConnFilter()!.VerifiedWired);   // no probes = a reported wired is trusted, not verified
        live.ConnectionFilter.Enabled = false;
        Assert.False(src.ConnFilter()!.Enabled);
    }

    [Fact]
    public async Task Lms_can_be_left_out()
    {
        Configure();
        _src.Cfg.MasterServer.ShareLms = false;
        await Pub().RunOnce(default);
        Assert.Empty(JsonSerializer.Deserialize<HeartbeatRequest>(_master.Calls.Single().Body)!.Lms);
    }

    [Fact]
    public async Task Switching_off_deregisters_once()
    {
        Configure();
        var p = Pub();
        await p.RunOnce(default);
        _src.Cfg.MasterServer.Enabled = false;
        await p.RunOnce(default);
        await p.RunOnce(default);
        Assert.Equal(new[] { MasterSigning.HeartbeatPath, MasterSigning.DeregisterPath }, _master.Calls.Select(c => c.Path));
        Assert.True(_master.Calls[1].SignatureOk);
        Assert.Equal("off", p.Current.Phase);
    }

    [Fact]
    public async Task Stop_deregisters()
    {
        Configure();
        var p = Pub();
        await p.RunOnce(default);
        await p.StopAsync(default);
        Assert.Equal(MasterSigning.DeregisterPath, _master.Calls.Last().Path);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "clock: too far", "clock")]
    [InlineData(HttpStatusCode.Unauthorized, "unauthorized", "server key")]
    [InlineData(HttpStatusCode.Forbidden, "disabled", "disabled")]
    [InlineData(HttpStatusCode.Conflict, "another", "public address")]
    public async Task Master_refusals_become_plain_errors(HttpStatusCode code, string error, string want)
    {
        Configure();
        _master.Status = code;
        _master.Error = error;
        var p = Pub();
        var next = await p.RunOnce(default);
        Assert.Equal("error", p.Current.Phase);
        Assert.Contains(want, p.Current.LastError);
        Assert.True(next >= 20);
    }

    [Fact]
    public async Task Unreachable_master_is_an_error_not_a_crash()
    {
        Configure();
        var p = new MasterPublisher(_src, new HttpClient(new ThrowingHandler()), _dir);
        await p.RunOnce(default);
        Assert.Equal("error", p.Current.Phase);
        Assert.Contains("reach", p.Current.LastError);
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => throw new HttpRequestException("connection refused");
    }
}

public sealed class MasterServerServiceTests : IDisposable
{
    private const string Credential = "srv-0a1b2c3d4e:AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA";
    private readonly string _dir = Directory.CreateTempSubdirectory("master-svc-").FullName;
    private readonly ServerJsonStore _store;
    private readonly MasterServerService _svc;

    public MasterServerServiceTests()
    {
        var path = Path.Combine(_dir, "server.json");
        File.Copy(Path.Combine(ServerJsonStoreTests.RepoRoot(), "Server-Infinite", "Configurations", "server.json"), path);
        _store = new ServerJsonStore(path);
        var src = new StoreSource(_store);
        _svc = new MasterServerService(_store, src, new MasterPublisher(src, new HttpClient(), _dir), _dir);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private sealed class StoreSource(ServerJsonStore store) : IMasterHeartbeatSource
    {
        public CardServerConfig Config() => store.ReadConfig();
        public MatchmakerStatusReply Status() => new("exvs2-matchmaking", "0.7.0", 0, 0, 0, 0, DateTime.UtcNow, 5);
        public IReadOnlyList<LmSummary> PublicLms() => Array.Empty<LmSummary>();
    }

    [Fact]
    public void Key_is_write_only_and_private()
    {
        var r = _svc.Save(new MasterServerSettingsRequest { Credential = Credential }, true);
        Assert.True(r.Success);
        var keyFile = Path.Combine(_dir, "master_server.key");
        Assert.Contains(Credential, File.ReadAllText(keyFile));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyFile));
        Assert.DoesNotContain("AQIDBAUG", JsonSerializer.Serialize(r));
        Assert.True(r.View!.KeySet);
        Assert.Equal("srv-0a1b2c3d4e", r.View.KeyServerId);
        Assert.Null(_svc.View(false).KeyFile);   // path only for a browser on this PC
        Assert.True(_svc.Save(new MasterServerSettingsRequest { ClearCredential = true }, true).Success);
        Assert.False(File.Exists(keyFile));
    }

    // [2026-11-20 F1] Settings paste box for extra masters: each URL with its own write-only key file
    [Fact]
    public void Extra_masters_are_saved_with_their_own_private_keys_and_removed_cleanly()
    {
        const string Cred2 = "srv-1111111111:AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA";
        const string Cred3 = "srv-2222222222:AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA";
        var r = _svc.Save(new MasterServerSettingsRequest
        {
            Url = "https://master.example.net", Credential = Credential,
            ExtraMasters = new() { new() { Url = "https://m2.example.net/", Credential = Cred2 }, new() { Url = "https://m3.example.net", Credential = Cred3 }, new() { Url = "" } },
        }, true);
        Assert.True(r.Success, string.Join(" ", r.Messages));
        var m = _store.ReadConfig().MasterServer;
        Assert.Equal(new[] { "https://m2.example.net", "https://m3.example.net" }, m.Urls);
        Assert.Equal(new[] { "master_server.2.key", "master_server.3.key" }, m.KeyFiles);
        Assert.Contains(Cred2, File.ReadAllText(Path.Combine(_dir, "master_server.2.key")));
        Assert.Contains(Cred3, File.ReadAllText(Path.Combine(_dir, "master_server.3.key")));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_dir, "master_server.3.key")));
        Assert.Contains(Credential, File.ReadAllText(Path.Combine(_dir, "master_server.key")));   // main key untouched
        var json = JsonSerializer.Serialize(r);
        Assert.DoesNotContain("AQIDBAUG", json);
        Assert.Equal(2, r.View!.ExtraMasters.Count);
        Assert.All(r.View.ExtraMasters, x => Assert.True(x.KeySet));
        Assert.Equal("srv-2222222222", r.View.ExtraMasters[1].KeyServerId);
        Assert.Equal(3, r.View.Masters.Count);

        // keep m3 (no new key = keep its saved one), drop m2: its key file goes, m3 keeps its file
        r = _svc.Save(new MasterServerSettingsRequest { ExtraMasters = new() { new() { Url = "https://m3.example.net" } } }, true);
        Assert.True(r.Success);
        m = _store.ReadConfig().MasterServer;
        Assert.Equal(new[] { "https://m3.example.net" }, m.Urls);
        Assert.Equal(new[] { "master_server.3.key" }, m.KeyFiles);
        Assert.False(File.Exists(Path.Combine(_dir, "master_server.2.key")));
        Assert.True(r.View!.ExtraMasters[0].KeySet);

        // leaving ExtraMasters out keeps the list; an empty list removes all
        Assert.True(_svc.Save(new MasterServerSettingsRequest { Description = "x" }, true).Success);
        Assert.Single(_store.ReadConfig().MasterServer.Urls!);
        Assert.True(_svc.Save(new MasterServerSettingsRequest { ExtraMasters = new() }, true).Success);
        Assert.True(_store.ReadConfig().MasterServer.Urls is null or { Count: 0 });
        Assert.False(File.Exists(Path.Combine(_dir, "master_server.3.key")));
        Assert.True(File.Exists(Path.Combine(_dir, "master_server.key")));
    }

    [Theory]
    [InlineData("ftp://m2", null, "http://")]
    [InlineData("https://master.example.net", null, "twice")]
    [InlineData("https://m2.example.net", "nonsense", "doesn't look like")]
    public void Bad_extra_masters_are_refused(string url, string? cred, string want)
    {
        var r = _svc.Save(new MasterServerSettingsRequest { Url = "https://master.example.net", ExtraMasters = new() { new() { Url = url, Credential = cred } } }, true);
        Assert.False(r.Success);
        Assert.Contains(want, string.Join(" ", r.Messages));
        Assert.True(_store.ReadConfig().MasterServer.Urls is null or { Count: 0 });
    }

    [Fact]
    public void At_most_four_extra_masters()
    {
        var r = _svc.Save(new MasterServerSettingsRequest { Url = "https://master.example.net",
            ExtraMasters = Enumerable.Range(2, 5).Select(i => new ExtraMasterEdit { Url = $"https://m{i}.example.net" }).ToList() }, true);
        Assert.False(r.Success);
        Assert.Contains("Up to 4", string.Join(" ", r.Messages));
    }

    [Fact]
    public void Turning_on_needs_complete_settings()
    {
        var r = _svc.Save(new MasterServerSettingsRequest { Enabled = true, Url = "https://master.example.net" }, true);
        Assert.False(r.Success);
        Assert.Equal("Incomplete", r.Status);
        Assert.False(_store.ReadConfig().MasterServer.Enabled);
        Assert.Equal("https://master.example.net", _store.ReadConfig().MasterServer.Url);   // the rest is still saved

        r = _svc.Save(new MasterServerSettingsRequest { Enabled = true, PublicEndpoint = "mm.example.net:28080", Credential = Credential, Region = "JP", Listed = false }, true);
        Assert.True(r.Success);
        var m = _store.ReadConfig().MasterServer;
        Assert.True(m.Enabled);
        Assert.Equal("JP", m.Region);
        Assert.False(m.Listed);
        Assert.Null(r.View!.Problem);

        Assert.True(_svc.Save(new MasterServerSettingsRequest { Enabled = false }, true).Success);
        Assert.False(_store.ReadConfig().MasterServer.Enabled);
    }

    [Theory]
    [InlineData("ftp://x", null, null, "master server address")]
    [InlineData(null, "http://user:pw@host:1", null, "user name")]
    [InlineData(null, "http://host:1/some/path", null, "base address")]
    [InlineData(null, null, "nonsense", "doesn't look like")]
    public void Bad_values_are_refused(string? url, string? endpoint, string? cred, string want)
    {
        var r = _svc.Save(new MasterServerSettingsRequest { Url = url, PublicEndpoint = endpoint, Credential = cred }, true);
        Assert.False(r.Success);
        Assert.Contains(want, string.Join(" ", r.Messages));
    }

    [Fact]
    public void Heartbeat_range_checked()
    {
        Assert.False(_svc.Save(new MasterServerSettingsRequest { HeartbeatSeconds = 5 }, true).Success);
        Assert.True(_svc.Save(new MasterServerSettingsRequest { HeartbeatSeconds = 60 }, true).Success);
        Assert.Equal(60, _store.ReadConfig().MasterServer.HeartbeatSeconds);
    }

    [Fact]
    public void Setup_has_a_master_step_after_games()
    {
        var steps = OperatorSettingsService.Steps;
        Assert.Contains("master", steps);
        Assert.DoesNotContain("password", steps); // [2026-12-17] the admin account replaces the password step
        Assert.True(Array.IndexOf(steps, "games") < Array.IndexOf(steps, "master"));
    }

    [Theory]
    [InlineData("Resource.resx")]
    [InlineData("Resource.en-US.resx")]
    public void Settings_and_setup_explain_the_benefit(string file)
    {
        var text = File.ReadAllText(Path.Combine(ServerJsonStoreTests.RepoRoot(), "WebUIInfinite", "Shared", "Resources", file));
        Assert.Contains("lists your server in every Client's server browser, so more players can find and join it", text);
        Assert.Contains("bigger player pool and faster matches", text);
        Assert.Contains("your stats stay on your server", text);
    }
}
