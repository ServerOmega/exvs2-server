using System.Text.Json;
using System.Text.Json.Nodes;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-08 profile] The shared profile's optional extras (suit wins/losses, match times and players, streak, rate history,
// frequent partner): validated and bounded like the rest, and an older card server that sends none is unchanged.
public class ProfileExtrasTests
{
    private const string Key = "0123456789abcdef0123456789abcdef";
    private const string MateKey = "fedcba9876543210fedcba9876543210";
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static ProfileSummaryIn Parse(string json) =>
        JsonSerializer.Deserialize<ProfileSummaryIn>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    [Fact]
    public void An_older_profile_without_extras_stays_the_same()
    {
        var o = PlayerProfileStore.Clean(Parse("""{"key":"@@0@@","level":10,"topSuits":[{"id":1001,"uses":4}],"recent":[{"mode":"free","win":true,"suitId":1001}]}""".Replace("@@0@@", (Key).ToString())), Key, Now);
        Assert.Null(o["streak"]);
        Assert.Null(o["rateHistory"]);
        Assert.Null(o["partner"]);
        Assert.Null(o["topSuits"]![0]!["wins"]);
        Assert.Null(o["recent"]![0]!["at"]);
        Assert.Null(o["recent"]![0]!["mate"]);
        Assert.Null(o["recent"]![0]!["foes"]);
    }

    [Fact]
    public void Suit_wins_and_losses_are_kept_only_when_they_add_up_to_the_battles()
    {
        var o = PlayerProfileStore.Clean(Parse("""{"key":"@@0@@","topSuits":[{"id":1001,"uses":10,"wins":6,"losses":4},{"id":1002,"uses":10,"wins":9,"losses":9},{"id":1003,"uses":5,"wins":5}]}""".Replace("@@0@@", (Key).ToString())), Key, Now);
        var s = o["topSuits"]!.AsArray();
        Assert.Equal(6, (long)s[0]!["wins"]!);
        Assert.Equal(4, (long)s[0]!["losses"]!);
        Assert.Null(s[1]!["wins"]);
        Assert.Null(s[2]!["wins"]);
        Assert.Equal(8, PlayerProfileStore.MaxTopSuits);
    }

    [Fact]
    public void Recent_matches_carry_a_sane_time_and_clean_players()
    {
        var at = Now.ToUnixTimeSeconds() - 300;
        var o = PlayerProfileStore.Clean(Parse("""
            {"key":"@@0@@","recent":[
              {"mode":"free","win":true,"suitId":1001,"at":@@1@@,"mate":{"name":"Char\u0000\u202E","suitId":1002,"key":"@@2@@"},
               "foes":[{"name":"Sayla","suitId":1003,"key":"not a key"},{"name":"CPU","cpu":true,"key":"@@2@@"},{"name":"A"},{"name":"B"},{"name":"C"}]},
              {"mode":"free","win":false,"suitId":1001,"at":@@3@@},
              {"mode":"free","win":false,"suitId":1001,"at":5}]}
            """.Replace("@@0@@", (Key).ToString()).Replace("@@1@@", (at).ToString()).Replace("@@2@@", (MateKey).ToString()).Replace("@@3@@", (Now.ToUnixTimeSeconds() + 86400).ToString())), Key, Now);
        var r = o["recent"]!.AsArray();
        Assert.Equal(at, (long)r[0]!["at"]!);
        Assert.Equal("Char", (string?)r[0]!["mate"]!["name"]);
        Assert.Equal(MateKey, (string?)r[0]!["mate"]!["key"]);
        var foes = r[0]!["foes"]!.AsArray();
        Assert.Equal(PlayerProfileStore.MaxFoes, foes.Count);
        Assert.Null(foes[0]!["key"]);                    // a bad key is dropped, the name stays
        Assert.True((bool)foes[1]!["cpu"]!);
        Assert.Null(foes[1]!["key"]);                    // a CPU has no profile to open
        Assert.Null(r[1]!["at"]);                        // the future is dropped, not corrected
        Assert.Null(r[2]!["at"]);
    }

    [Fact]
    public void Streak_rate_history_and_partner_are_bounded()
    {
        var rates = string.Join(",", Enumerable.Range(0, 30).Select(i => 1500 + i));
        var o = PlayerProfileStore.Clean(Parse("""
            {"key":"@@0@@","streak":{"win":true,"count":4},
             "rateHistory":{"solo":[@@1@@],"team":[1,2]},
             "partner":{"name":"Char","key":"@@2@@","matches":23,"wins":99}}
            """.Replace("@@0@@", (Key).ToString()).Replace("@@1@@", (rates).ToString()).Replace("@@2@@", (MateKey).ToString())), Key, Now);
        Assert.True((bool)o["streak"]!["win"]!);
        Assert.Equal(4, (long)o["streak"]!["count"]!);
        var solo = o["rateHistory"]!["solo"]!.AsArray();
        Assert.Equal(PlayerProfileStore.MaxRates, solo.Count);
        Assert.Equal(1529, (double)solo[^1]!);           // the latest points are kept
        Assert.Empty(o["rateHistory"]!["team"]!.AsArray());   // two points are not a history
        Assert.Equal("Char", (string?)o["partner"]!["name"]);
        Assert.Equal(MateKey, (string?)o["partner"]!["key"]);
        Assert.Equal(23, (long)o["partner"]!["wins"]!);   // wins can't exceed the matches
    }

    [Fact]
    public void Nonsense_extras_are_dropped()
    {
        var o = PlayerProfileStore.Clean(Parse("""
            {"key":"@@0@@","streak":{"win":true,"count":0},"rateHistory":{"solo":[1,2,-5,200000],"team":[]},
             "partner":{"name":"","matches":3,"wins":1}}
            """.Replace("@@0@@", (Key).ToString())), Key, Now);
        Assert.Null(o["streak"]);
        Assert.Null(o["rateHistory"]);                    // out-of-range points are dropped, and two are no history
    }

    [Fact]
    public void A_stored_profile_never_holds_ids_or_addresses()
    {
        var o = PlayerProfileStore.Clean(Parse("""
            {"key":"@@0@@","partner":{"name":"Char","matches":3,"wins":1,"pilotId":123456,"ip":"an-address"},
             "recent":[{"mode":"free","win":true,"suitId":1001,"mate":{"name":"Char","pilotId":42,"cardId":7}}]}
            """.Replace("@@0@@", (Key).ToString())), Key, Now);
        var json = o.ToJsonString();
        Assert.DoesNotContain("pilot", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cardId", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("an-address", json);
    }

    [Fact]
    public void A_peers_profile_with_extras_is_revalidated()
    {
        var node = JsonNode.Parse("""{"key":"@@0@@","streak":{"win":false,"count":2},"partner":{"name":"Char","matches":5,"wins":3}}""".Replace("@@0@@", (Key).ToString()));
        var o = PlayerProfileStore.FromPeer(node, Key)!;
        Assert.Equal(2, (long)o["streak"]!["count"]!);
        Assert.Equal(5, (long)o["partner"]!["matches"]!);
    }
}
