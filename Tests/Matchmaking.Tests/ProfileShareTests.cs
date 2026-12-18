using System.Text.Json;
using System.Text.Json.Nodes;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [2026-11-22 profiles] Shared player profiles: validation, old opt-outs ignored, key on player rows / seats, federation lookup.
public class ProfileShareTests
{
    private const string Key = "0123456789abcdef0123456789abcdef";
    private const string Key2 = "fedcba9876543210fedcba9876543210";

    private static ProfileSummaryIn Sample(string key = Key) => new()
    {
        Key = key, Level = 120, Prestige = 2,
        ClassSolo = new ProfileClassIn { ClassId = 3, Grade = 4, Rate = 1234.5 },
        ClassTeam = new ProfileClassIn { ClassId = 2, Grade = 9, Rate = 800 },
        Favorites = new() { 1001, 1002, 0, 1001 },
        TopSuits = new() { new() { Id = 1001, Uses = 40 }, new() { Id = 1003, Uses = 12 } },
        Modes = new() { new() { Mode = "class-solo", Wins = 30, Losses = 20 }, new() { Mode = "class-team", Wins = 5, Losses = 5 } },
        Title = "Ace Pilot", TitleId = 77, GaugeId = 5,
        Recent = new() { new() { Mode = "class-solo", Win = true, SuitId = 1001 }, new() { Mode = "class-team", Win = false, SuitId = 1003 } },
    };

    [Fact]
    public void ShareOnStoresAValidatedCopyAndAnOldOptOutNoLongerDropsIt()
    {
        var s = new PlayerProfileStore();
        s.Apply(7, hidden: false, share: true, Sample(), now: 10);
        var p = s.Get(Key, 11)!;
        Assert.Equal(120, (int)p["level"]!);
        Assert.Equal(3u, (uint)p["classSolo"]!["classId"]!);
        Assert.Equal(2, p["favorites"]!.AsArray().Count);   // 0 and the repeat are dropped
        Assert.Equal("Ace Pilot", (string?)p["title"]);
        Assert.Equal(Key, s.KeyOf(7, 11));
        // a heartbeat without the profile (null share) keeps it
        s.Apply(7, false, null, null, 20);
        Assert.NotNull(s.Get(Key, 21));
        // [2026-12-08] an older Client's opt-out (share false, no profile) is ignored: the stored profile stays
        s.Apply(7, false, false, null, 30);
        Assert.NotNull(s.Get(Key, 31));
        Assert.Equal(Key, s.KeyOf(7, 31));
        // ...and an opt-out that still carries a summary stores it
        s.Apply(7, false, false, Sample(), 40);
        Assert.NotNull(s.Get(Key, 41));
    }

    [Fact]
    public void AnotherPilotCannotTakeOverALiveProfileKey()
    {
        // [2026-11-22 bug hunt] the key is public (player rows / seats): a different pilot posting it must not
        // overwrite the owner's profile while the owner is still reporting
        var s = new PlayerProfileStore();
        s.Apply(7, false, true, Sample(), 10);
        var evil = Sample(); evil.Title = "HIJACK"; evil.Level = 9999;
        s.Apply(8, false, true, evil, 20);
        Assert.Equal("Ace Pilot", (string?)s.Get(Key, 21)!["title"]);
        Assert.Equal(Key, s.KeyOf(7, 21));
        Assert.Null(s.KeyOf(8, 21));
        Assert.Equal(1, s.RefusedTakeovers);
        // the owner opting out does not hand it to the other pilot either; the other pilot can share it on its next report
        s.Apply(7, false, null, null, 100);   // heartbeat keeps the claim
        s.Apply(8, false, true, evil, 150);
        Assert.Equal("Ace Pilot", (string?)s.Get(Key, 151)!["title"]);
        // a card that really moved (old pilot quiet for ClaimSeconds) takes its key with it
        s.Apply(9, false, true, Sample(), 100 + PlayerProfileStore.ClaimSeconds + 1);
        Assert.Equal(Key, s.KeyOf(9, 100 + PlayerProfileStore.ClaimSeconds + 2));
        Assert.Null(s.KeyOf(7, 100 + PlayerProfileStore.ClaimSeconds + 2));
    }

    [Fact]
    public void HiddenFlagDoesNotDropASharedProfile()
    {
        var s = new PlayerProfileStore();
        s.Apply(7, false, true, Sample(), 1);
        s.Apply(7, hidden: true, share: true, Sample(), 2);
        Assert.NotNull(s.Get(Key, 3));
    }

    [Fact]
    public void BadInputIsDroppedNotClamped()
    {
        var s = new PlayerProfileStore();
        var bad = new ProfileSummaryIn
        {
            Key = Key, Level = -5, Prestige = 1000,
            ClassSolo = new ProfileClassIn { ClassId = 9, Grade = 3, Rate = 5 },
            ClassTeam = new ProfileClassIn { ClassId = 2, Grade = 50, Rate = double.NaN },
            Favorites = Enumerable.Range(1, 50).Select(i => (long)i).Append(5_000_000).ToList(),
            TopSuits = new() { new() { Id = -1, Uses = 4 }, new() { Id = 1, Uses = -4 }, new() { Id = 2, Uses = 3 } },
            Modes = new() { new() { Mode = "<script>", Wins = 1 }, new() { Mode = "CLASS-SOLO", Wins = 99_999_999, Losses = 1 } },
            Title = "  Hi\u0000\u202Ethere " + new string('x', 200),
            Recent = Enumerable.Range(0, 40).Select(_ => new ProfileResultIn { Mode = "class-solo", Win = true, SuitId = 9_999_999 }).ToList(),
        };
        s.Apply(1, false, true, bad, 1);
        var p = s.Get(Key, 1)!;
        Assert.Null(p["level"]);
        Assert.Null(p["prestige"]);
        Assert.Null(p["classSolo"]);
        Assert.Equal(0u, (uint)p["classTeam"]!["grade"]!);
        Assert.Equal(0.0, (double)p["classTeam"]!["rate"]!);
        Assert.Equal(PlayerProfileStore.MaxFavorites, p["favorites"]!.AsArray().Count);
        Assert.Single(p["topSuits"]!.AsArray());
        var mode = Assert.Single(p["modes"]!.AsArray())!;
        Assert.Equal("class-solo", (string?)mode["mode"]);
        Assert.Equal(0, (long)mode["wins"]!);
        var title = (string)p["title"]!;
        Assert.True(title.Length <= PlayerProfileStore.MaxTitleChars);
        Assert.DoesNotContain('\u0000', title);
        Assert.DoesNotContain('\u202E', title);
        Assert.Equal(PlayerProfileStore.MaxRecent, p["recent"]!.AsArray().Count);
        Assert.Equal(0u, (uint)p["recent"]![0]!["suitId"]!);
        // a bad key stores nothing
        s.Apply(2, false, true, new ProfileSummaryIn { Key = "../../etc", Level = 3 }, 1);
        Assert.Null(s.KeyOf(2, 1));
        Assert.Equal(1, s.Count);
    }

    [Fact]
    public void ProfilesExpireAndTheStoreIsBounded()
    {
        var s = new PlayerProfileStore();
        s.Apply(1, false, true, Sample(), 0);
        Assert.Null(s.Get(Key, PlayerProfileStore.KeepAfterSeconds + 1));
        for (uint i = 1; i <= PlayerProfileStore.MaxProfiles + 50; i++)
            s.Apply(i, false, true, Sample(i.ToString("x32")), i);
        Assert.True(s.Count <= PlayerProfileStore.MaxProfiles);
    }

    [Fact]
    public void ServedProfileCarriesNoIdentifiers()
    {
        var s = new PlayerProfileStore();
        s.Apply(4242424, false, true, Sample(), 1);
        var p = s.Get(Key, 1)!;
        Assert.DoesNotContain("4242424", p.ToJsonString());
        static IEnumerable<string> Names(JsonNode? n) => n switch
        {
            JsonObject o => o.SelectMany(kv => Names(kv.Value).Prepend(kv.Key)),
            JsonArray a => a.SelectMany(Names),
            _ => Array.Empty<string>(),
        };
        foreach (var name in Names(p))
            foreach (var bad in new[] { "pilot", "card", "serial", "access", "ip", "addr", "chip" })
                Assert.False(name.Contains(bad, StringComparison.OrdinalIgnoreCase), name);
    }

    [Fact]
    public void PlayerRowsAndSeatsCarryTheKeyOfEveryStoredProfile()
    {
        var profiles = new PlayerProfileStore();
        var presence = new PlayerPresenceStore { ProfileKeyOf = profiles.KeyOf };
        presence.Upsert(new PresenceReport { PilotId = 11, Name = "Sharer" }, 1);
        presence.Upsert(new PresenceReport { PilotId = 12, Name = "OldOptOut" }, 1);
        presence.Upsert(new PresenceReport { PilotId = 13, Name = "NoSummary" }, 1);
        profiles.Apply(11, false, true, Sample(), 1);
        profiles.Apply(12, false, false, Sample(Key2), 1);   // [2026-12-08] share false no longer matters: the summary is stored
        var mm = new Matchmaker(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1);
        var list = presence.Build(mm.GetStatusCounts(2), mm.GetLiveCabinets(2), 2, 90, 200, "test", 5, DateTime.UtcNow);
        Assert.Equal(Key, list.Players.Single(r => r.Name == "Sharer").ProfileKey);
        Assert.Equal(Key2, list.Players.Single(r => r.Name == "OldOptOut").ProfileKey);
        Assert.Null(list.Players.Single(r => r.Name == "NoSummary").ProfileKey);
        Assert.Contains("\"profileKey\":\"" + Key, JsonSerializer.Serialize(list));
        Assert.Equal(Key, presence.ProfileOf(11, 2, 90)!.ProfileKey);
        Assert.Equal(Key2, presence.ProfileOf(12, 2, 90)!.ProfileKey);
        // federation wire: carried, cleaned, ignored when hidden
        var wire = FederationNode.PubTo(presence.ProfileOf(11, 2, 90));
        Assert.Equal(Key, FederationNode.PubFrom(wire)!.ProfileKey);
        wire!["pk"] = "NOT-A-KEY";
        Assert.Null(FederationNode.PubFrom(wire)!.ProfileKey);
    }

    [Fact]
    public async Task PeersServeSharedProfilesAndKeepThemAfterAnOldOptOut()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101);
        var fr = w.Add("fr", 202);
        var laProfiles = new PlayerProfileStore();
        w.Start();
        la.Node.LocalProfile = k => laProfiles.Get(k, 1);
        fr.Node.LocalProfile = _ => null;
        await w.Pump(2);
        laProfiles.Apply(5, false, true, Sample(), 1);
        var got = await fr.Node.FetchProfileAsync(Key, CancellationToken.None);
        Assert.NotNull(got);
        Assert.Equal(120, (int)got!["level"]!);
        Assert.Null(await fr.Node.FetchProfileAsync(Key2, CancellationToken.None));
        Assert.Null(await fr.Node.FetchProfileAsync("nope", CancellationToken.None));
        // [2026-12-08] an older Client's opt-out on the home server no longer removes it: a peer still gets it
        laProfiles.Apply(5, false, false, null, 2);
        var fresh = new FedWorld();
        var a = fresh.Add("la", 101);
        var b = fresh.Add("fr", 202);
        fresh.Start();
        a.Node.LocalProfile = k => laProfiles.Get(k, 2);
        await fresh.Pump(2);
        Assert.NotNull(await b.Node.FetchProfileAsync(Key, CancellationToken.None));
    }

    [Fact]
    public async Task PeersSendTheOwnersFriendIdBesideASharedProfile()
    {
        // [2026-12-18 cross-server friend id] the /profile answer carries pilotId beside the profile, and the asking peer keeps it
        var w = new FedWorld();
        var la = w.Add("la", 101);
        var fr = w.Add("fr", 202);
        var laProfiles = new PlayerProfileStore();
        w.Start();
        la.Node.LocalProfile = k => laProfiles.Get(k, 1);
        la.Node.LocalProfilePilot = k => laProfiles.PilotOf(k, 1);
        fr.Node.LocalProfile = _ => null;
        await w.Pump(2);
        laProfiles.Apply(101_000_005, false, true, Sample(), 1);
        var (got, pilot) = await fr.Node.FetchProfileWithPilotAsync(Key, CancellationToken.None);
        Assert.NotNull(got);
        Assert.Equal(120, (int)got!["level"]!);
        Assert.False(got.AsObject().ContainsKey("pilotId"));   // never inside the profile
        Assert.Equal(101_000_005u, pilot);
        // cached: still there, and the profile-only call still works
        Assert.Equal(101_000_005u, (await fr.Node.FetchProfileWithPilotAsync(Key, CancellationToken.None)).PilotId);
        Assert.NotNull(await fr.Node.FetchProfileAsync(Key, CancellationToken.None));
        // misses carry no id
        var miss = await fr.Node.FetchProfileWithPilotAsync(Key2, CancellationToken.None);
        Assert.Null(miss.Profile);
        Assert.Equal(0u, miss.PilotId);
    }

    [Fact]
    public async Task AnOlderPeerThatSendsNoFriendIdStillServesItsProfile()
    {
        // an older server never sets LocalProfilePilot, so its /profile answer has no pilotId: profile served, id 0
        var w = new FedWorld();
        var la = w.Add("la", 101);
        var fr = w.Add("fr", 202);
        var laProfiles = new PlayerProfileStore();
        w.Start();
        la.Node.LocalProfile = k => laProfiles.Get(k, 1);
        await w.Pump(2);
        laProfiles.Apply(101_000_005, false, true, Sample(), 1);
        var (got, pilot) = await fr.Node.FetchProfileWithPilotAsync(Key, CancellationToken.None);
        Assert.NotNull(got);
        Assert.Equal(0u, pilot);
    }
}
