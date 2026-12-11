using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Exvs2.Master;
using Exvs2.Master.Auth;
using Exvs2.Master.Boards;
using Exvs2.Master.Protocol;
using Exvs2.Master.Registry;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MasterServer.Tests;

/// <summary>exvs2-lobbies 2026-12-06: the master pulls each verified server's signed board, keeps the last good one for 15
/// minutes, merges them and serves the public merged board with no ids.</summary>
public sealed class BoardAggregatorTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new() { UtcNow = DateTime.UtcNow };
    private readonly MasterOptions _o = new() { VerifyEndpoints = false, BoardMinMatches = 5 };
    private readonly KeyStore _keys;
    private readonly ServerRegistry _reg;
    private readonly FakeFeeds _net = new();

    public BoardAggregatorTests()
    {
        _keys = new KeyStore(Path.Combine(_dir.Path, "keys.json"), _clock);
        _reg = new ServerRegistry(() => _o, _clock);
    }

    public void Dispose() { _net.Dispose(); _dir.Dispose(); }

    private static string Pid(int i) => "p1-" + i.ToString("x").PadLeft(24, '0');

    /// <summary>Stands in for matchmakers: checks the signature with the server's own key like the real feed does.</summary>
    private sealed class FakeFeeds : HttpMessageHandler
    {
        public readonly Dictionary<string, byte[]> Keys = new();                       // host -> key
        public readonly Dictionary<string, Func<string, (int Status, string Body)>> Hosts = new();   // host -> board -> reply
        public readonly Dictionary<string, string> IdOfHost = new();
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Calls++;
            var host = req.RequestUri!.Host;
            if (!Hosts.TryGetValue(host, out var serve)) throw new HttpRequestException("down");
            long.TryParse(req.Headers.GetValues(MasterSigning.HeaderTimestamp).First(), out var ts);
            var ok = req.Method == HttpMethod.Get
                && req.Headers.GetValues(MasterSigning.HeaderServer).First() == IdOfHost[host]
                && MasterSigning.Verify(Keys[host], "GET", req.RequestUri.PathAndQuery, ts, req.Headers.GetValues(MasterSigning.HeaderNonce).First(),
                    ReadOnlySpan<byte>.Empty, req.Headers.GetValues(MasterSigning.HeaderSignature).First());
            if (!ok) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            var board = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query)["board"]!;
            var (status, body) = serve(board);
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static string Feed(string board, params object[] rows) => JsonSerializer.Serialize(new { service = "exvs2-matchmaking", v = 1, board, rows });
    private static object Row(int pid, string? name, uint cw, uint cl, uint rw, uint rl, uint cls = 3, float rate = 1600, bool hidden = false) => new
    {
        pid = Pid(pid), name, hidden,
        confirmed = new { wins = cw, losses = cl, classId = cls, grade = 2, rate, topSuitId = 0 },
        reported = new { wins = rw, losses = rl, classId = cls, grade = 2, rate, topSuitId = 0 },
    };

    /// <summary>Registers a server the way a heartbeat does and marks it verified.</summary>
    private string Add(string host, string name, bool verified = true, Func<string, (int, string)>? serve = null)
    {
        var issued = _keys.Add(name);
        MasterSigning.TryParseCredential(issued.Credential, out var id, out var key);
        Assert.True(_reg.Upsert(id, name, new HeartbeatRequest { Name = name, Endpoint = "http://" + host + ":28080", Region = "US" }, "203.0.113.9").Ok);
        var e = _reg.All().Single(x => x.Id == id);
        if (verified) _reg.MarkVerified(id, e.Endpoint, true, null);
        _net.Keys[host] = key; _net.IdOfHost[host] = id;
        if (serve is not null) _net.Hosts[host] = serve;
        return id;
    }

    private BoardAggregator Agg() => new(_reg, _keys, new TestOptions(_o), _clock, NullLogger<BoardAggregator>.Instance, _net);

    private sealed class TestOptions(MasterOptions o) : IOptionsMonitor<MasterOptions>
    {
        public MasterOptions CurrentValue => o;
        public MasterOptions Get(string? name) => o;
        public IDisposable? OnChange(Action<MasterOptions, string?> listener) => null;
    }

    [Fact]
    public async Task One_player_on_two_servers_is_one_row_with_capped_totals_and_no_id_in_the_snapshot()
    {
        Add("a.example.net", "LA", serve: b => (200, Feed(b, Row(1, "Amuro", 30, 5, 30, 5), Row(2, "Kamille", 10, 0, 10, 0))));
        Add("b.example.net", "Paris", serve: b => (200, Feed(b, Row(1, "Amuro", 15, 5, 45, 10))));
        var agg = Agg();
        await agg.RunOnce(default);
        var snap = agg.Current!;
        Assert.Equal(2, snap.Servers.Listed); Assert.Equal(2, snap.Servers.Answered); Assert.Empty(snap.Servers.Skipped);
        var solo = snap.Pages["class-solo"];
        var row = solo.Rows.Single(r => r.Name == "Amuro");
        Assert.Equal(45u, row.Wins); Assert.Equal(10u, row.Losses);      // 30+15 and 5+5, capped by the card's 45/10
        Assert.Equal(2, solo.Rows.Count);
        Assert.DoesNotContain("p1-", JsonSerializer.Serialize(snap));
    }

    [Fact]
    public async Task Matches_confirmed_on_servers_without_the_snapshot_reach_the_row_of_the_server_that_holds_it()
    {
        // 2026-12-08: LA holds the card's snapshot (name, class, total) and confirmed none of its matches; Paris and Taipei confirmed
        // them and hold no snapshot ("snapshot": false, no card total)
        static object Home(int pid, string name) => new
        {
            pid = Pid(pid), name, hidden = false, snapshot = true,
            confirmed = new { wins = 0u, losses = 0u, classId = 0u, grade = 0u, rate = 0f, topSuitId = 7u },
            reported = new { wins = 39u, losses = 88u, classId = 2u, grade = 4u, rate = 1650f, topSuitId = 7u },
        };
        static object Away(int pid, uint w, uint l) => new
        {
            pid = Pid(pid), name = (string?)null, hidden = false, snapshot = false,
            confirmed = new { wins = w, losses = l, classId = 0u, grade = 0u, rate = 0f, topSuitId = 0u },
            reported = (object?)null,
        };
        Add("a.example.net", "LA", serve: b => (200, Feed(b, Home(1, "BIG"))));
        Add("b.example.net", "Paris", serve: b => (200, Feed(b, Away(1, 12, 18))));
        Add("c.example.net", "Taipei", serve: b => (200, Feed(b, Away(1, 17, 22))));
        var agg = Agg();
        await agg.RunOnce(default);
        var solo = agg.Current!.Pages["class-solo"];
        var row = Assert.Single(solo.Rows);
        Assert.Equal("BIG", row.Name);
        Assert.Equal((29u, 40u), (row.Wins, row.Losses));
        Assert.Equal((2u, 4u), (row.ClassId, row.Grade));
        Assert.DoesNotContain("p1-", JsonSerializer.Serialize(agg.Current));
    }

    [Fact]
    public async Task A_server_that_stops_answering_keeps_its_last_board_for_15_minutes_then_is_skipped_by_name()
    {
        Add("a.example.net", "LA", serve: b => (200, Feed(b, Row(1, "Amuro", 20, 5, 20, 5))));
        Add("b.example.net", "Paris", serve: b => (200, Feed(b, Row(2, "Kamille", 20, 5, 20, 5))));
        var agg = Agg();
        await agg.RunOnce(default);
        Assert.Equal(2, agg.Current!.Pages["mix"].Rows.Count);

        _net.Hosts.Remove("b.example.net");                              // Paris goes offline
        _clock.Advance(60);
        await agg.RunOnce(default);
        Assert.Equal(2, agg.Current!.Servers.Answered);                  // last good board still counts
        Assert.Equal(2, agg.Current.Pages["mix"].Rows.Count);

        _clock.Advance(15 * 60);
        _reg.Upsert(_reg.All().First(e => e.Data.Name == "LA").Id, "LA", new HeartbeatRequest { Name = "LA", Endpoint = "http://a.example.net:28080", Region = "US" }, "203.0.113.9");
        _reg.Upsert(_reg.All().First(e => e.Data.Name == "Paris").Id, "Paris", new HeartbeatRequest { Name = "Paris", Endpoint = "http://b.example.net:28080", Region = "US" }, "203.0.113.9");
        await agg.RunOnce(default);
        var s = agg.Current!;
        Assert.Equal(2, s.Servers.Listed); Assert.Equal(1, s.Servers.Answered);
        Assert.Equal(new[] { "Paris" }, s.Servers.Skipped);
        Assert.Equal("Amuro", Assert.Single(s.Pages["mix"].Rows).Name);

        _net.Hosts["b.example.net"] = b => (200, Feed(b, Row(2, "Kamille", 20, 5, 20, 5)));   // and comes back
        await agg.RunOnce(default);
        Assert.Equal(2, agg.Current!.Servers.Answered);
    }

    [Fact]
    public async Task Unverified_servers_and_servers_that_decline_or_send_junk_are_skipped_and_never_merged()
    {
        Add("a.example.net", "LA", serve: b => (200, Feed(b, Row(1, "Amuro", 20, 5, 20, 5))));
        Add("u.example.net", "Unverified", verified: false, serve: b => (200, Feed(b, Row(9, "Sneaky", 90, 0, 90, 0))));
        Add("n.example.net", "Not sharing", serve: b => (404, "{\"error\":\"not-found\"}"));
        Add("j.example.net", "Junk", serve: b => (200, "{\"service\":\"something-else\",\"board\":\"" + b + "\",\"rows\":[]}"));
        Add("w.example.net", "Wrong board", serve: b => (200, Feed("mix", Row(8, "Other", 50, 0, 50, 0))));
        Add("x.example.net", "Not json", serve: b => (200, "<html>nope</html>"));
        var agg = Agg();
        await agg.RunOnce(default);
        var s = agg.Current!;
        Assert.Equal(6, s.Servers.Listed); Assert.Equal(1, s.Servers.Answered);
        Assert.Equal(5, s.Servers.Skipped.Count);
        Assert.Equal("Amuro", Assert.Single(s.Pages["class-solo"].Rows).Name);
    }

    [Fact]
    public async Task A_signature_the_server_refuses_means_skipped_not_a_crash_and_with_no_answers_there_is_no_board()
    {
        var id = Add("a.example.net", "LA", serve: b => (200, Feed(b, Row(1, "Amuro", 20, 5, 20, 5))));
        _net.Keys["a.example.net"] = new byte[32];                       // the server has another key now
        var agg = Agg();
        await agg.RunOnce(default);
        Assert.Null(agg.Current);
        _net.Keys["a.example.net"] = _keys.Find(id)!.KeyBytes;
        await agg.RunOnce(default);
        Assert.NotNull(agg.Current);
    }

    [Fact]
    public async Task A_disabled_key_a_stale_server_and_an_unlisted_server_are_not_pulled()
    {
        var a = Add("a.example.net", "LA", serve: b => (200, Feed(b, Row(1, "Amuro", 20, 5, 20, 5))));
        Add("b.example.net", "Paris", serve: b => (200, Feed(b, Row(2, "Kamille", 20, 5, 20, 5))));
        _keys.SetEnabled(_keys.List().Single(k => k.Label == "Paris").Id, false);
        var agg = Agg();
        await agg.RunOnce(default);
        Assert.Equal(1, agg.Current!.Servers.Listed);
        Assert.Single(agg.Current.Pages["mix"].Rows);
    }

    [Fact]
    public async Task A_huge_reply_is_refused()
    {
        _o.BoardMaxBytes = 10_000;
        Add("a.example.net", "LA", serve: b => (200, Feed(b, Enumerable.Range(1, 400).Select(i => Row(i, "P" + i, 20, 5, 20, 5)).ToArray())));
        var agg = Agg();
        await agg.RunOnce(default);
        Assert.Null(agg.Current);
    }

    [Fact]
    public async Task The_public_endpoint_serves_the_merged_board_with_servers_and_no_ids()
    {
        using var f = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Master:DataDir", _dir.Path);
            b.UseSetting("Master:VerifyEndpoints", "false");
            b.UseSetting("Master:BoardPullSeconds", "3600");
            b.UseSetting("Master:ListRequestsPerMinute", "100");
            b.ConfigureServices(s =>
            {
                s.RemoveAll<IClock>(); s.AddSingleton<IClock>(_clock);
                s.RemoveAll<BoardAggregator>();
                s.AddSingleton(sp => new BoardAggregator(sp.GetRequiredService<ServerRegistry>(), sp.GetRequiredService<KeyStore>(),
                    sp.GetRequiredService<IOptionsMonitor<MasterOptions>>(), _clock, NullLogger<BoardAggregator>.Instance, _net));
            });
        });
        var keys = f.Services.GetRequiredService<KeyStore>();
        var reg = f.Services.GetRequiredService<ServerRegistry>();
        foreach (var (host, name, feed) in new[] { ("a.example.net", "LA", (Func<string, string>)(b => Feed(b, Row(1, "Amuro", 30, 5, 30, 5)))),
                                                    ("b.example.net", "Paris", b => Feed(b, Row(1, "Amuro", 15, 5, 45, 10), Row(2, null, 8, 2, 8, 2, hidden: true))) })
        {
            var issued = keys.Add(name);
            MasterSigning.TryParseCredential(issued.Credential, out var id, out var key);
            Assert.True(reg.Upsert(id, name, new HeartbeatRequest { Name = name, Endpoint = "http://" + host + ":28080", Region = "US" }, "203.0.113.9").Ok);
            reg.MarkVerified(id, reg.All().Single(e => e.Id == id).Endpoint, true, null);
            _net.Keys[host] = key; _net.IdOfHost[host] = id; _net.Hosts[host] = b => (200, feed(b));
        }
        var c = f.CreateClient();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await c.GetAsync("/api/v1/leaderboard/class-solo")).StatusCode);   // nothing pulled yet
        await f.Services.GetRequiredService<BoardAggregator>().RunOnce(default);
        var res = await c.GetAsync("/api/v1/leaderboard/class-solo?limit=50");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var text = await res.Content.ReadAsStringAsync();
        Assert.DoesNotContain("p1-", text);
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        Assert.Equal("exvs2-master", root.GetProperty("service").GetString());
        Assert.Equal(2, root.GetProperty("servers").GetProperty("listed").GetInt32());
        Assert.Equal(2, root.GetProperty("servers").GetProperty("answered").GetInt32());
        Assert.Equal(0, root.GetProperty("servers").GetProperty("skipped").GetArrayLength());
        var rows = root.GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);
        var amuro = rows.Single(r => r.GetProperty("name").ValueKind == JsonValueKind.String);
        Assert.Equal(45, amuro.GetProperty("wins").GetInt32());
        Assert.Equal(10, amuro.GetProperty("losses").GetInt32());
        Assert.True(rows.Single(r => r.GetProperty("hidden").GetBoolean()).GetProperty("name").ValueKind == JsonValueKind.Null);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/api/v1/leaderboard/nope")).StatusCode);
        foreach (var board in new[] { "class-team", "mix" }) Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/v1/leaderboard/" + board)).StatusCode);
    }
}
