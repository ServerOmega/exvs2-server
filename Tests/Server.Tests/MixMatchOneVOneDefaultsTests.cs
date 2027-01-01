using System.Text.Json.Nodes;
using ServerInfinite.Operator;
using Xunit;

namespace Server.Tests;

// Mix Match 1v1 stays off unless an operator turns the flags on. Shipped templates and omitted keys
// keep the classic rule: a Mix room starts only with 4 humans.
public class MixMatchOneVOneDefaultsTests
{
    [Fact]
    public void Code_defaults_keep_mix_1v1_off()
    {
        var cfg = new ServerInfinite.Models.Config.OnlineMatchingConfigurations();
        Assert.False(cfg.ShuffleNextSearchMerge);
        Assert.False(cfg.ShuffleInSessionRecall);
        Assert.True(cfg.NoCpuPartner);
        Assert.True(cfg.ShuffleHoldForMerge);
    }

    [Fact]
    public void Shipped_server_json_keeps_mix_1v1_off()
    {
        var path = Path.Combine(ServerJsonStoreTests.RepoRoot(), "Server-Infinite", "Configurations", "server.json");
        var text = File.ReadAllText(path);
        Assert.Contains("\"ShuffleNextSearchMerge\": false", text);
        Assert.Contains("\"ShuffleInSessionRecall\": false", text);
        var cfg = ServerJsonStore.Bind(text.TrimStart('\uFEFF'))!;
        Assert.False(cfg.OnlineMatching.ShuffleNextSearchMerge);
        Assert.False(cfg.OnlineMatching.ShuffleInSessionRecall);
    }

    [Fact]
    public void Missing_mix_1v1_keys_bind_to_off()
    {
        const string json = """
            { "CardServerConfig": { "OnlineMatching": { "Enabled": true, "NoCpuPartner": true } } }
            """;
        var cfg = ServerJsonStore.Bind(json)!;
        Assert.False(cfg.OnlineMatching.ShuffleNextSearchMerge);
        Assert.False(cfg.OnlineMatching.ShuffleInSessionRecall);
    }

    [Theory]
    [InlineData("tools/vps/server.vps.json")]
    [InlineData("tools/vps/server.vps.pair-keep-searching.json")]
    public void Vps_templates_keep_mix_1v1_off(string relative)
    {
        var path = Path.Combine(ServerJsonStoreTests.RepoRoot(), relative.Replace('/', Path.DirectorySeparatorChar));
        var root = JsonNode.Parse(File.ReadAllText(path).TrimStart('\uFEFF'))!.AsObject();
        var om = root["CardServerConfig"]!["OnlineMatching"]!.AsObject();
        Assert.False(om["ShuffleNextSearchMerge"]!.GetValue<bool>());
        Assert.False(om["ShuffleInSessionRecall"]!.GetValue<bool>());
    }
}
