// exvs2-lobbies 2026-12-08 cross-match links: which listed servers cross-match with each other.
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.Master;
using Exvs2.Master.Auth;
using Exvs2.Master.Protocol;
using Exvs2.Master.Registry;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace MasterServer.Tests;

public sealed class CrossMatchLinksTests
{
    private static CrossMatchLinks.Node N(string id, string? fed, params string[]? links) => new(id, fed, links);
    private static CrossMatchLinks.Node Unknown(string id, string? fed) => new(id, fed, null);

    [Fact]
    public void Mutual_links_form_a_group_named_by_the_lowest_id()
    {
        var r = CrossMatchLinks.Compute(new[]
        {
            N("la", "srv1-a", "srv1-b", "srv1-c"), N("paris", "srv1-b", "srv1-a"), N("taipei", "srv1-c", "srv1-a"),
        });
        Assert.Equal(3, r.Count);
        Assert.All(r.Values, v => Assert.Equal("la", v.Group));
        Assert.Equal(new[] { "paris", "taipei" }, r["la"].With);
        Assert.Equal(new[] { "la" }, r["paris"].With);   // paris and taipei are in one group but not linked to each other
        Assert.Equal(new[] { "la" }, r["taipei"].With);
    }

    [Fact]
    public void One_sided_link_does_not_count()
    {
        var r = CrossMatchLinks.Compute(new[] { N("la", "srv1-a", "srv1-x"), N("tokyo", "srv1-x") });
        Assert.Equal("", r["la"].Group);
        Assert.Empty(r["la"].With);
        Assert.Equal("", r["tokyo"].Group);
        Assert.Empty(r["tokyo"].With);
    }

    [Fact]
    public void Server_that_did_not_report_is_unknown_not_unlinked()
    {
        var r = CrossMatchLinks.Compute(new[] { N("la", "srv1-a", "srv1-b"), Unknown("old", "srv1-b") });
        Assert.True(r.ContainsKey("la"));
        Assert.Empty(r["la"].With);
        Assert.False(r.ContainsKey("old"));
    }

    [Fact]
    public void Server_without_a_verified_federation_id_has_no_links_but_is_known()
    {
        var r = CrossMatchLinks.Compute(new[] { N("la", null, "srv1-b"), N("paris", "srv1-b", "srv1-a") });
        Assert.Empty(r["la"].With);
        Assert.Empty(r["paris"].With);
    }

    [Fact]
    public void Two_servers_claiming_one_federation_id_are_both_ignored()
    {
        var r = CrossMatchLinks.Compute(new[]
        {
            N("la", "srv1-a", "srv1-b"), N("paris", "srv1-b", "srv1-a"), N("copycat", "srv1-b", "srv1-a"),
        });
        Assert.Equal("", r["paris"].Group);
        Assert.Equal("", r["copycat"].Group);
        Assert.Empty(r["la"].With);
    }

    [Fact]
    public void Chains_are_one_group_and_a_separate_pair_is_its_own()
    {
        var r = CrossMatchLinks.Compute(new[]
        {
            N("b", "srv1-b", "srv1-a", "srv1-c"), N("a", "srv1-a", "srv1-b"), N("c", "srv1-c", "srv1-b"),
            N("y", "srv1-y", "srv1-z"), N("z", "srv1-z", "srv1-y"), N("solo", "srv1-s"),
        });
        Assert.Equal("a", r["c"].Group);
        Assert.Equal("a", r["b"].Group);
        Assert.Equal("y", r["z"].Group);
        Assert.Equal("", r["solo"].Group);
    }

    [Fact]
    public void Result_does_not_depend_on_the_order_of_the_input()
    {
        var nodes = new[] { N("la", "srv1-a", "srv1-b"), N("paris", "srv1-b", "srv1-a", "srv1-c"), N("taipei", "srv1-c", "srv1-b") };
        var one = JsonSerializer.Serialize(CrossMatchLinks.Compute(nodes).OrderBy(kv => kv.Key).ToList());
        var two = JsonSerializer.Serialize(CrossMatchLinks.Compute(nodes.Reverse()).OrderBy(kv => kv.Key).ToList());
        Assert.Equal(one, two);
    }

    [Fact]
    public void Self_links_and_junk_ids_are_dropped()
    {
        var r = CrossMatchLinks.Compute(new[] { N("la", "srv1-a", "srv1-a", "", "nonsense") });
        Assert.Empty(r["la"].With);
        Assert.Equal(new[] { "srv1-ok" }, CrossMatchLinks.CleanLinks(new[] { "srv1-ok", "srv1-ok", "x", "srv1-bad id", "srv1-", "http://peer.example" }));
        Assert.Equal(CrossMatchLinks.MaxLinksPerServer, CrossMatchLinks.CleanLinks(Enumerable.Range(0, 500).Select(i => "srv1-" + i)).Count);
    }
}

/// <summary>Through the real HTTP app: heartbeats in, public list out.</summary>
public sealed class CrossMatchLinksApiTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new() { UtcNow = DateTime.UtcNow };
    private readonly WebApplicationFactory<Program> _f;

    public CrossMatchLinksApiTests()
    {
        _f = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Master:DataDir", _dir.Path);
            b.UseSetting("Master:AllowPrivateEndpoints", "true");
            b.UseSetting("Master:VerifyEndpoints", "false");
            b.UseSetting("Master:ListCacheSeconds", "0");
            b.UseSetting("Master:ListRequestsPerMinute", "600");
            b.UseSetting("Master:ListBurst", "100");
            b.UseSetting("Master:HeartbeatsPerMinutePerServer", "60");
            b.UseSetting("Master:HeartbeatBurstPerServer", "10");
            b.UseSetting("Master:SignedRequestsPerMinutePerIp", "600");
            b.UseSetting("Master:SignedBurstPerIp", "100");
            b.ConfigureServices(s => { s.RemoveAll<IClock>(); s.AddSingleton<IClock>(_clock); });
        });
    }

    public void Dispose() { _f.Dispose(); _dir.Dispose(); }

    private DateTimeOffset Now => new(_clock.UtcNow, TimeSpan.Zero);

    private sealed record Srv(KeyStore.Issued Key, FedKey Fed, string Name, int Port);

    private Srv Make(string name, int port) => new(_f.Services.GetRequiredService<KeyStore>().Add(name), FedKey.Create(), name, port);

    private async Task Beat(HttpClient c, Srv s, IEnumerable<string>? links, bool descriptor = true)
    {
        MasterSigning.TryParseCredential(s.Key.Credential, out var id, out var key);
        var hb = new HeartbeatRequest
        {
            Name = s.Name, Endpoint = "http://127.0.0.1:" + s.Port, Region = "Test", Version = "0.8.0", GameVersion = "IB-1.13", Online = 1,
            Descriptor = descriptor ? FedDescriptor.Build(s.Fed, 1, Now, "http://127.0.0.1:" + s.Port, s.Name, "0.8.0", "IB-1.13", 101, new[] { FedCaps2.Sign }, true) : null,
            FedLinks = links?.ToList(),
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(hb);
        var ts = Now.ToUnixTimeSeconds();
        var nonce = MasterSigning.NewNonce();
        using var req = new HttpRequestMessage(HttpMethod.Post, MasterSigning.HeartbeatPath) { Content = new ByteArrayContent(bytes) };
        req.Content.Headers.ContentType = new("application/json");
        req.Headers.Add(MasterSigning.HeaderServer, id);
        req.Headers.Add(MasterSigning.HeaderTimestamp, ts.ToString());
        req.Headers.Add(MasterSigning.HeaderNonce, nonce);
        req.Headers.Add(MasterSigning.HeaderSignature, MasterSigning.Sign(key, "POST", MasterSigning.HeartbeatPath, ts, nonce, bytes));
        var res = await c.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    private static async Task<Dictionary<string, JsonNode>> Rows(HttpClient c, string query = "")
    {
        var doc = JsonNode.Parse(await c.GetStringAsync(MasterSigning.ListPath + query))!;
        return doc["servers"]!.AsArray().ToDictionary(n => (string)n!["name"]!, n => n!);
    }

    [Fact]
    public async Task List_shows_mutual_links_and_not_one_sided_ones()
    {
        var c = _f.CreateClient();
        var la = Make("LA", 28081); var paris = Make("Paris", 28082); var tokyo = Make("Tokyo", 28083); var lone = Make("Lone", 28084);
        await Beat(c, la, new[] { paris.Fed.ServerId, tokyo.Fed.ServerId });
        await Beat(c, paris, new[] { la.Fed.ServerId });
        await Beat(c, tokyo, Array.Empty<string>());            // LA lists Tokyo, Tokyo doesn't list LA
        await Beat(c, lone, Array.Empty<string>());
        var rows = await Rows(c);

        var cm = rows["LA"]["crossMatch"]!;
        Assert.Equal(new[] { (string)rows["Paris"]["id"]! }, cm["with"]!.AsArray().Select(x => (string)x!).ToArray());
        Assert.Equal((string)rows["Paris"]["crossMatch"]!["group"]!, (string)cm["group"]!);
        Assert.NotEqual("", (string)cm["group"]!);
        Assert.Equal("", (string)rows["Tokyo"]["crossMatch"]!["group"]!);
        Assert.Empty(rows["Tokyo"]["crossMatch"]!["with"]!.AsArray());
        Assert.Equal("", (string)rows["Lone"]["crossMatch"]!["group"]!);
    }

    [Fact]
    public async Task Older_server_without_links_has_no_crossMatch_field()
    {
        var c = _f.CreateClient();
        var old = Make("Old", 28085);
        await Beat(c, old, null);
        var rows = await Rows(c);
        Assert.Null(rows["Old"]["crossMatch"]);
    }

    [Fact]
    public async Task Filtering_the_list_never_changes_the_groups_and_single_row_matches()
    {
        var c = _f.CreateClient();
        var la = Make("LA", 28086); var paris = Make("Paris", 28087);
        await Beat(c, la, new[] { paris.Fed.ServerId });
        await Beat(c, paris, new[] { la.Fed.ServerId });
        var all = await Rows(c);
        var one = await Rows(c, "?q=Paris");
        Assert.Single(one);
        Assert.Equal((string)all["Paris"]["crossMatch"]!["group"]!, (string)one["Paris"]["crossMatch"]!["group"]!);
        Assert.NotEqual("", (string)one["Paris"]["crossMatch"]!["group"]!);
        var id = (string)all["Paris"]["id"]!;
        var single = JsonNode.Parse(await c.GetStringAsync(MasterSigning.ListPath + "/" + id))!;
        Assert.Equal((string)one["Paris"]["crossMatch"]!["group"]!, (string)single["crossMatch"]!["group"]!);
    }

    [Fact]
    public async Task A_link_disappears_when_one_side_stops_listing_the_other()
    {
        var c = _f.CreateClient();
        var la = Make("LA", 28088); var paris = Make("Paris", 28089);
        await Beat(c, la, new[] { paris.Fed.ServerId });
        await Beat(c, paris, new[] { la.Fed.ServerId });
        Assert.NotEqual("", (string)(await Rows(c))["LA"]["crossMatch"]!["group"]!);
        await Beat(c, paris, Array.Empty<string>());
        Assert.Equal("", (string)(await Rows(c))["LA"]["crossMatch"]!["group"]!);
    }

    [Fact]
    public async Task Public_list_has_no_federation_ids_or_addresses_beyond_the_existing_fields()
    {
        var c = _f.CreateClient();
        var la = Make("LA", 28090); var paris = Make("Paris", 28091);
        await Beat(c, la, new[] { paris.Fed.ServerId });
        await Beat(c, paris, new[] { la.Fed.ServerId });
        var text = await c.GetStringAsync(MasterSigning.ListPath);
        Assert.DoesNotContain("srv1-", text);
        Assert.DoesNotContain("fedLinks", text);
    }

    [Fact]
    public async Task Federation_ids_are_listed_only_when_the_operator_opts_in()
    {
        using var f2 = _f.WithWebHostBuilder(b => b.UseSetting("Master:ListFederationIds", "true"));
        var c = f2.CreateClient();
        var la = new Srv(f2.Services.GetRequiredService<KeyStore>().Add("LA"), FedKey.Create(), "LA", 28090);
        await Beat(c, la, null);
        var text = await c.GetStringAsync(MasterSigning.ListPath);
        Assert.Contains("\"fedId\":\"" + la.Fed.ServerId + "\"", text);
        Assert.DoesNotContain("fedLinks", text);   // which peers it links with stays private
    }
}
