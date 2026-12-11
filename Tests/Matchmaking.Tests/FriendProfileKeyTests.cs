using System.Text.Json;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>
/// [2026-11-23] GET /tag/friends list items carry profileKey when that player is sharing a profile
/// (same rule as GET /tag/profile/{key}). The Client already reads the camelCase field "profileKey".
/// </summary>
public class FriendProfileKeyTests
{
    private const uint A = 1_000_002, B = 2_000_002, C = 3_000_001, D = 1_000_009;
    private const string KeyB = "0123456789abcdef0123456789abcdef";
    private const string KeyC = "fedcba9876543210fedcba9876543210";
    private const string KeyD = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static ProfileSummaryIn Sample(string key) => new()
    {
        Key = key, Level = 10,
        Modes = new() { new() { Mode = "class-solo", Wins = 1, Losses = 0 } },
    };

    private static (FriendStore F, PlayerProfileStore P) NewSharing(params (uint Pilot, string Key)[] sharing)
    {
        var p = new PlayerProfileStore();
        foreach (var (pilot, key) in sharing)
            p.Apply(pilot, hidden: false, share: true, Sample(key), now: 10);
        var f = new FriendStore { ProfileKeyOf = (id, _) => p.KeyOf(id, 11) };
        return (f, p);
    }

    private static FriendEntry Item(FriendStore f, uint self, uint other, string tab = "friends") =>
        Assert.Single(f.List(self, new FriendQuery { Tab = tab, PageSize = 100 }).Items, e => e.PilotId == other);

    [Fact]
    public void MutualFriendKeepsItsProfileKeyAfterAnOldOptOut()
    {
        var (f, p) = NewSharing((B, KeyB));
        f.Request(A, "a", B, "web");
        f.Accept(B, "b", A);

        Assert.Equal(KeyB, Item(f, A, B).ProfileKey);
        Assert.Null(Item(f, B, A).ProfileKey);   // A never shared

        // [2026-12-08] an older Client's opt-out is ignored: the key stays while the profile is stored
        p.Apply(B, hidden: false, share: false, null, now: 20);
        f.ProfileKeyOf = (id, _) => p.KeyOf(id, 21);
        Assert.Equal(KeyB, Item(f, A, B).ProfileKey);
    }

    [Fact]
    public void IncomingOutgoingAndBlockedRowsUseTheSameSharingRule()
    {
        var (f, _) = NewSharing((B, KeyB), (C, KeyC), (D, KeyD));
        f.Request(B, "b", A, "web");            // incoming for A
        f.Request(A, "a", C, "web");            // outgoing for A
        f.Block(A, D, "web");

        Assert.Equal(KeyB, Item(f, A, B, "incoming").ProfileKey);
        Assert.Equal(KeyC, Item(f, A, C, "outgoing").ProfileKey);
        Assert.Equal(KeyD, Item(f, A, D, "blocked").ProfileKey);

        // the other side of a pending request also sees a key only if A is sharing — A is not
        Assert.Null(Item(f, B, A, "outgoing").ProfileKey);
        Assert.Null(Item(f, C, A, "incoming").ProfileKey);
    }

    [Fact]
    public void HiddenFlagStillSendsAKey_ExpiredProfilesDoNot()
    {
        var p = new PlayerProfileStore();
        p.Apply(B, hidden: false, share: true, Sample(KeyB), now: 10);
        p.Apply(C, hidden: true, share: true, Sample(KeyC), now: 10);   // hide flag is ignored
        var f = new FriendStore { ProfileKeyOf = (id, _) => p.KeyOf(id, 11) };
        f.Request(A, "a", B, "web"); f.Accept(B, "b", A);
        f.Request(A, "a", C, "web"); f.Accept(C, "c", A);

        Assert.Equal(KeyB, Item(f, A, B).ProfileKey);
        Assert.Equal(KeyC, Item(f, A, C).ProfileKey);

        f.ProfileKeyOf = (id, _) => p.KeyOf(id, 10 + PlayerProfileStore.KeepAfterSeconds + 1);
        Assert.Null(Item(f, A, B).ProfileKey);
    }

    [Fact]
    public void NoHookOrInvalidKeyLeavesTheFieldNull()
    {
        var f = new FriendStore();
        f.Request(A, "a", B, "web"); f.Accept(B, "b", A);
        Assert.Null(Item(f, A, B).ProfileKey);   // default: no ProfileKeyOf

        f.ProfileKeyOf = (_, _) => "../etc/passwd";
        Assert.Null(Item(f, A, B).ProfileKey);

        f.ProfileKeyOf = (_, _) => throw new InvalidOperationException("boom");
        Assert.Null(Item(f, A, B).ProfileKey);   // List must not throw
        Assert.Equal(B, Item(f, A, B).PilotId);
    }

    [Fact]
    public void ProfileKeyIsNotWrittenToFriendsJson()
    {
        var path = Path.Combine(Path.GetTempPath(), $"friends-pk-{Guid.NewGuid():n}.json");
        try
        {
            var f = new FriendStore(path) { ProfileKeyOf = (_, _) => KeyB };
            f.Request(A, "a", B, "web"); f.Accept(B, "b", A);
            Assert.Equal(KeyB, Item(f, A, B).ProfileKey);
            var json = File.ReadAllText(path);
            Assert.DoesNotContain("profileKey", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(KeyB, json, StringComparison.OrdinalIgnoreCase);

            var g = new FriendStore(path);   // restart without a hook
            Assert.Equal(FriendLinkState.Friends, g.StateOf(A, B));
            Assert.Null(Item(g, A, B).ProfileKey);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void WireJsonUsesProfileKeyAndOmitsItWhenNull()
    {
        // ASP.NET Core serializes controller results with JsonSerializerDefaults.Web (camelCase).
        var opts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var (f, _) = NewSharing((B, KeyB));
        f.Request(A, "a", B, "web"); f.Accept(B, "b", A);
        f.Request(C, "c", A, "web");   // C is not sharing

        var page = f.List(A, new FriendQuery { Tab = "requests", PageSize = 100 });
        page.Items.AddRange(f.List(A, new FriendQuery { Tab = "friends", PageSize = 100 }).Items);
        var json = JsonSerializer.Serialize(page, opts);
        using var doc = JsonDocument.Parse(json);
        var items = doc.RootElement.GetProperty("items");
        string? KeyOf(uint id)
        {
            foreach (var e in items.EnumerateArray())
                if (e.GetProperty("pilotId").GetUInt32() == id)
                    return e.TryGetProperty("profileKey", out var k) ? k.GetString() : null;
            throw new InvalidOperationException($"pilot {id} missing from items");
        }
        Assert.Contains("\"profileKey\":", json, StringComparison.Ordinal);
        Assert.Equal(KeyB, KeyOf(B));
        Assert.Null(KeyOf(C));   // omitted when not sharing (JsonIgnore WhenWritingNull)
        Assert.DoesNotContain("cardId", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("chipId", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("accessCode", json, StringComparison.OrdinalIgnoreCase);

        // Older Clients that don't know the field still deserialize the rest of the page.
        var legacy = JsonSerializer.Deserialize<LegacyFriendPage>(json, opts)!;
        Assert.Contains(legacy.Items, e => e.PilotId == B && e.Name == "b");
        Assert.Contains(legacy.Items, e => e.PilotId == C);
        Assert.Equal(2, legacy.Items.Count);
    }

    private sealed class LegacyFriendPage
    {
        public List<LegacyItem> Items { get; set; } = new();
    }

    private sealed class LegacyItem
    {
        public uint PilotId { get; set; }
        public string Name { get; set; } = "";
        // intentionally no ProfileKey — older Clients ignore unknown fields
    }
}
