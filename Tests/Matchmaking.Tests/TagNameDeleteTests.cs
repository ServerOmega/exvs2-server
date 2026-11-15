using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>2026-11-15: renames reach every invite of a pilot; either partner can delete a shared code.</summary>
public class TagNameDeleteTests
{
    private static (TagInviteStore Store, string Code) Team(string? path = null)
    {
        var store = new TagInviteStore(path);
        var code = store.Create(1_000_001, "server");
        store.Join(code, 2_000_001, "friend");
        return (store, code);
    }

    [Fact]
    public void UpdateNameChangesCreatorAndPartnerNamesInEveryInviteOfThatPilot()
    {
        var (store, code) = Team();
        var code2 = store.Create(3_000_001, "third");
        store.Join(code2, 1_000_001, "server");
        var open = store.Create(1_000_001, "server"); // an open code of the same pilot is renamed too

        Assert.Equal(3, store.UpdateName(1_000_001, "server(2)"));
        Assert.Equal("server(2)", store.Get(code)!.CreatorName);
        Assert.Equal("friend", store.Get(code)!.PartnerName);
        Assert.Equal("server(2)", store.Get(code2)!.PartnerName);
        Assert.Equal("third", store.Get(code2)!.CreatorName);
        Assert.Equal("server(2)", store.Get(open)!.CreatorName);
        Assert.Equal(0, store.UpdateName(1_000_001, "server(2)")); // unchanged = no write
    }

    [Fact]
    public void UpdateNameIgnoresBlankUnknownAndZeroPilots()
    {
        var (store, code) = Team();
        Assert.Equal(0, store.UpdateName(1_000_001, "   "));
        Assert.Equal(0, store.UpdateName(1_000_001, null));
        Assert.Equal(0, store.UpdateName(0, "x"));
        Assert.Equal(0, store.UpdateName(9_000_001, "stranger"));
        Assert.Equal("server", store.Get(code)!.CreatorName);
    }

    [Fact]
    public void NamesAreTrimmedStrippedOfControlCharactersAndBounded()
    {
        Assert.Equal("ab", TagInviteStore.CleanName("  a\u0000\nb\u200B  "));
        Assert.Equal("", TagInviteStore.CleanName(null));
        Assert.Equal(TagInviteStore.MaxNameLength, TagInviteStore.CleanName(new string('x', 500)).Length);
        Assert.Equal("ＳＥＲＶＥＲ", TagInviteStore.CleanName("ＳＥＲＶＥＲ")); // fullwidth names survive

        var (store, code) = Team();
        store.UpdateName(2_000_001, new string('y', 100));
        Assert.Equal(new string('y', TagInviteStore.MaxNameLength), store.Get(code)!.PartnerName);
        var c2 = store.Create(5_000_001, "\tTabbed\t");
        Assert.Equal("Tabbed", store.Get(c2)!.CreatorName);
    }

    [Fact]
    public void RejoinWithABlankNameKeepsTheStoredName()
    {
        var (store, code) = Team();
        store.Join(code, 2_000_001, "");
        Assert.Equal("friend", store.Get(code)!.PartnerName);
    }

    [Fact]
    public void RenamePersistsAcrossRestart()
    {
        var path = Path.Combine(Path.GetTempPath(), "tag-name-test-" + Guid.NewGuid().ToString("n") + ".json");
        try
        {
            var (store, code) = Team(path);
            store.UpdateName(2_000_001, "friend(2)");
            var reloaded = new TagInviteStore(path);
            Assert.Equal("friend(2)", reloaded.Get(code)!.PartnerName);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(1_000_001u)]
    [InlineData(2_000_001u)]
    public void EitherPartnerCanDeleteAndTheCodeLeavesEveryRegistration(uint by)
    {
        var (store, code) = Team();
        var other = store.Create(1_000_001, "server");
        store.Join(other, 4_000_001, "fourth");
        store.RegisterSearch(1_000_001, new[] { code, other });
        store.RegisterSearch(2_000_001, new[] { code });
        Assert.Equal(2, store.CodesForAm(1_000_001).Count);

        Assert.True(store.Delete(code.ToLowerInvariant(), by));

        Assert.Null(store.Get(code));
        Assert.Equal(new[] { other }, store.CodesForAm(1_000_001));
        Assert.Empty(store.CodesForAm(2_000_001));
        Assert.DoesNotContain(store.ForPilot(1_000_001), i => i.Code == code);
        Assert.Empty(store.ForPilot(2_000_001)); // nothing left for a sync to re-create
        Assert.Throws<InvalidOperationException>(() => store.Join(code, 2_000_001, "friend"));
    }

    [Fact]
    public void DeleteByAStrangerIsRefusedAndKeepsTheTeam()
    {
        var (store, code) = Team();
        store.RegisterSearch(1_000_001, new[] { code });
        Assert.Throws<InvalidOperationException>(() => store.Delete(code, 9_000_001));
        Assert.NotNull(store.Get(code));
        Assert.Single(store.CodesForAm(1_000_001));
    }

    [Fact]
    public void DeleteOfAMissingCodeIsANoOpAndBadInputIsRefused()
    {
        var (store, code) = Team();
        Assert.True(store.Delete(code, 1_000_001));
        Assert.False(store.Delete(code, 1_000_001)); // retry is harmless
        Assert.False(store.Delete("ZZZZZZZZ", 1_000_001));
        Assert.Throws<InvalidOperationException>(() => store.Delete("SHORT", 1_000_001));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Delete(code, 0));
    }

    [Fact]
    public void CreatorCanDeleteAnOpenUnjoinedCode()
    {
        var store = new TagInviteStore();
        var code = store.Create(1_000_001, "server");
        Assert.True(store.Delete(code, 1_000_001));
        Assert.NotEqual(code, store.Create(1_000_001, "server")); // a fresh code, not the deleted one
    }

    [Fact]
    public void DeletePersistsAcrossRestart()
    {
        var path = Path.Combine(Path.GetTempPath(), "tag-delete-test-" + Guid.NewGuid().ToString("n") + ".json");
        try
        {
            var (store, code) = Team(path);
            store.RegisterSearch(2_000_001, new[] { code });
            store.Delete(code, 2_000_001);
            var reloaded = new TagInviteStore(path);
            Assert.Null(reloaded.Get(code));
            Assert.Empty(reloaded.CodesForAm(2_000_001));
            Assert.Equal(0, reloaded.Count);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void MatchmakerStopsPairingOnADeletedCode()
    {
        var store = new TagInviteStore();
        var mm = new Matchmaker { Invites = store };
        var code = store.Create(1_000_001, "a");
        store.Join(code, 2_000_001, "b");
        mm.RegisterTagSearch(1_000_001, new[] { code });
        Assert.Single(store.CodesForAm(1_000_001));
        store.Delete(code, 1_000_001);
        mm.RegisterTagSearch(1_000_001, new[] { code }); // a stale card server re-registering the old code
        Assert.Empty(store.CodesForAm(1_000_001));
    }
}
