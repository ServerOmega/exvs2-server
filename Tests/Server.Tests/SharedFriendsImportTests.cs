using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ServerInfinite.Common.Friends;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;
using Xunit;

namespace Server.Tests;

public sealed class SharedFriendsImportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "friends-import-" + Guid.NewGuid().ToString("N"));
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const uint A = 2_012_345_678, B = A + 1, C = A + 2, D = A + 3;
    private const string CardA = "aaaaaaaaaaaaaaaaaaaaaa", CardB = "bbbbbbbbbbbbbbbbbbbbbb";

    public SharedFriendsImportTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    private object Source(string name, FriendStore friends, Dictionary<uint, string> cards)
    {
        var friendFile = Path.Combine(_dir, name + "-friends.json");
        var bindingFile = Path.Combine(_dir, name + "-bindings.json");
        File.WriteAllText(friendFile, friends.ExportState());
        File.WriteAllText(bindingFile, JsonSerializer.Serialize(new
        {
            pilotBindings = cards.ToDictionary(p => p.Key, p => new { passId = p.Value, boundUtc = DateTime.UtcNow }),
        }, Json));
        return new { friendsFile = Path.GetFileName(friendFile), bindingsFile = Path.GetFileName(bindingFile) };
    }

    private string Manifest(params object[] sources)
        => ManifestWith(null, Array.Empty<SharedFriendsImport.Resolution>(), sources);

    private string ManifestWith(string? existingAuthorityFile, SharedFriendsImport.Resolution[] keepRegionLists, params object[] sources)
    {
        var path = Path.Combine(_dir, "manifest.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new { version = 1, sources, existingAuthorityFile, keepRegionLists }, Json));
        return path;
    }

    private (int Status, SharedFriendsImport.Report Report) Review(string manifest, string name = "review")
    {
        var report = Path.Combine(_dir, name + ".json");
        var status = SharedFriendsImport.Run(new[] { "review", manifest, report }, new StringWriter());
        return (status, JsonSerializer.Deserialize<SharedFriendsImport.Report>(File.ReadAllText(report), Json)!);
    }

    [Fact]
    public void ReviewedSeedPreservesConsentBlocksAndIdentitiesWithoutTouchingSources()
    {
        var f = new FriendStore { AutoTagTeam = false };
        f.Request(A, "Synthetic A", B);
        f.Accept(B, "Synthetic B", A);
        f.Request(C, "Synthetic C", D);
        var cards = new Dictionary<uint, string>
        {
            [A] = CardA,
            [B] = CardB,
            [C] = "cccccccccccccccccccccc",
            [D] = "dddddddddddddddddddddd"
        };
        var g = new FriendStore { AutoTagTeam = false };
        g.Block(A + 4, A + 5);
        var extra = new Dictionary<uint, string> { [A + 4] = "eeeeeeeeeeeeeeeeeeeeee", [A + 5] = "ffffffffffffffffffffff" };
        var manifest = Manifest(Source("one", f, cards), Source("two", g, extra));
        var before = Directory.GetFiles(_dir).ToDictionary(p => p, File.ReadAllBytes);
        var (status, report) = Review(manifest);
        Assert.Equal(0, status);
        Assert.Empty(report.Conflicts);
        Assert.Equal((6, 1, 1, 1), (report.Identities, report.Friendships, report.Pending, report.Blocks));
        var output = Path.Combine(_dir, "authority.json");
        Assert.Equal(0, SharedFriendsImport.Run(new[] { "apply", manifest, output, report.ReviewSha256 }, new StringWriter()));
        foreach (var (path, contents) in before) Assert.Equal(contents, File.ReadAllBytes(path));
        var cfg = new CardServerConfig();
        cfg.Friends.Shared.Mode = "authority";
        cfg.Friends.Shared.StateFile = output;
        var authority = new SharedFriendAuthority(Options.Create(cfg));
        Assert.Equal(FriendLinkState.Friends, authority.Read(A, CardA, "", s => s.StateOf(A, B)!));
        Assert.Equal(FriendLinkState.Pending, authority.Read(C, cards[C], "", s => s.StateOf(C, D)!));
        Assert.Equal(new[] { A + 5 }, authority.Read(A + 4, extra[A + 4], "", s => s.BlockedIds(A + 4)));
        var unknown = Assert.Throws<SharedFriendsException>(() => authority.ValidateIdentity(A + 10, "new-card"));
        Assert.Equal("friends-identity-unseeded", unknown.Error);
        var thief = Assert.Throws<SharedFriendsException>(() => authority.ValidateIdentity(A, "different-card"));
        Assert.Equal("friends-identity-conflict", thief.Error);
        Assert.Equal(1, SharedFriendsImport.Run(new[] { "apply", manifest, output, report.ReviewSha256 }, new StringWriter()));
    }

    [Fact]
    public void OverlappingAbsentHistoryAndReciprocalPendingAreConflictsNeverMutualConsent()
    {
        var f = new FriendStore { AutoTagTeam = false };
        f.Request(A, "A", B);
        var g = new FriendStore { AutoTagTeam = false };
        g.Request(B, "B", A);
        var cards = new Dictionary<uint, string> { [A] = CardA, [B] = CardB };
        var manifest = Manifest(Source("one", f, cards), Source("two", g, cards));
        var (status, report) = Review(manifest);
        Assert.Equal(1, status);
        Assert.Contains(report.Conflicts, c => c.Code == "consent-conflict");
        Assert.Equal(0, report.Friendships);
        var output = Path.Combine(_dir, "forbidden.json");
        Assert.Equal(1, SharedFriendsImport.Run(new[] { "apply", manifest, output, report.ReviewSha256 }, new StringWriter()));
        Assert.False(File.Exists(output));

        manifest = Manifest(Source("one", f, cards), Source("two", new FriendStore(), cards));
        report = Review(manifest, "absent").Report;
        Assert.Contains(report.Conflicts, c => c.Code == "overlapping-history-conflict");
        var blocked = new FriendStore();
        blocked.Block(B, A);
        manifest = Manifest(Source("one", f, cards), Source("two", blocked, cards));
        report = Review(manifest, "blocked").Report;
        Assert.Contains(report.Conflicts, c => c.Code == "block-link-conflict");
    }

    [Fact]
    public void UnprovenConflictingAndDivergentIdentitiesRequireReview()
    {
        var f = new FriendStore { AutoTagTeam = false };
        f.Request(A, "A", B);
        var manifest = Manifest(Source("one", f, new() { [A] = CardA }),
            Source("two", new FriendStore(), new() { [A] = CardB, [C] = CardA }));
        var report = Review(manifest).Report;
        Assert.Contains(report.Conflicts, c => c.Code == "missing-proven-identity");
        Assert.Contains(report.Conflicts, c => c.Code == "pilot-card-conflict");
        Assert.Contains(report.Conflicts, c => c.Code == "card-pilot-diverged");
    }

    [Fact]
    public void ChangedInputsOrWrongFingerprintCannotWriteSeedOrOverwriteAnExistingFile()
    {
        var f = new FriendStore { AutoTagTeam = false };
        var manifest = Manifest(Source("one", f, new() { [A] = CardA }));
        var (_, report) = Review(manifest);
        var path = Path.Combine(_dir, "output.json");
        Assert.Equal(1, SharedFriendsImport.Run(new[] { "apply", manifest, path, new string('0', 64) }, new StringWriter()));
        File.AppendAllText(Path.Combine(_dir, "one-friends.json"), " ");
        Assert.Equal(1, SharedFriendsImport.Run(new[] { "apply", manifest, path, report.ReviewSha256 }, new StringWriter()));
        Assert.False(File.Exists(path));
        var (_, fresh) = Review(manifest, "second");
        File.WriteAllText(path, "do not replace");
        var digest = SHA256.HashData(File.ReadAllBytes(path));
        Assert.Equal(1, SharedFriendsImport.Run(new[] { "apply", manifest, path, fresh.ReviewSha256 }, new StringWriter()));
        Assert.Equal(digest, SHA256.HashData(File.ReadAllBytes(path)));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void MalformedBindingExportIsRefusedWithoutPublishingAnArtifact()
    {
        var manifest = Manifest(Source("bad", new FriendStore(), new() { [A] = CardA }));
        File.WriteAllText(Path.Combine(_dir, "bad-bindings.json"),
            JsonSerializer.Serialize(new { pilotBindings = new Dictionary<uint, object> { [A] = new { passId = CardA, boundUtc = 123 } } }, Json));
        var report = Path.Combine(_dir, "bad-report.json");
        var output = new StringWriter();
        Assert.Equal(1, SharedFriendsImport.Run(new[] { "review", manifest, report }, output));
        Assert.False(File.Exists(report));
        Assert.DoesNotContain(CardA, output.ToString());
    }

    [Fact]
    public void IncrementalEnrollmentPreservesExistingGraphIdentitiesAndReplayBarriersAcrossRestart()
    {
        var f = new FriendStore { AutoTagTeam = false };
        f.Request(A, "A", B);
        f.Accept(B, "B", A);
        f.Block(B, D);
        f.Request(D, "D", A);
        var existing = Path.Combine(_dir, "existing.json");
        SharedFriendAuthority.WriteSeed(existing, f.ExportState(), new() { [A] = CardA, [B] = CardB, [D] = "dddddddddddddddddddddd" });
        var cfg = new CardServerConfig();
        cfg.Friends.Shared.Mode = "authority";
        cfg.Friends.Shared.StateFile = existing;
        var authority = new SharedFriendAuthority(Options.Create(cfg));
        authority.Execute(A, CardA, "v1.a.b.c.keep-receipt.sig", s => s.Request(A, "A", B));
        var before = File.ReadAllBytes(existing);
        var source = Source("new-player", new FriendStore(), new() { [C] = "cccccccccccccccccccccc" });
        var manifest = ManifestWith("existing.json", Array.Empty<SharedFriendsImport.Resolution>(), source);
        var (status, report) = Review(manifest);
        Assert.Equal(0, status);
        Assert.Equal(3, report.ExistingIdentities);
        Assert.Equal(4, report.Identities);
        var output = Path.Combine(_dir, "enrolled.json");
        Assert.Equal(0, SharedFriendsImport.Run(new[] { "apply", manifest, output, report.ReviewSha256 }, new StringWriter()));
        Assert.Equal(before, File.ReadAllBytes(existing));
        using var original = JsonDocument.Parse(before);
        using var updated = JsonDocument.Parse(File.ReadAllBytes(output));
        Assert.Equal(original.RootElement.GetProperty("friends").GetString(), updated.RootElement.GetProperty("friends").GetString());
        Assert.Equal(original.RootElement.GetProperty("proofs").GetRawText(), updated.RootElement.GetProperty("proofs").GetRawText());
        cfg.Friends.Shared.StateFile = output;
        var restarted = new SharedFriendAuthority(Options.Create(cfg));
        restarted.ValidateIdentity(C, "cccccccccccccccccccccc");
        Assert.Equal(FriendLinkState.Friends, restarted.Read(A, CardA, "", s => s.StateOf(A, B)!));
        Assert.Equal(FriendLinkState.Pending, restarted.Read(A, CardA, "", s => s.StateOf(D, A)!));
        Assert.Equal(new[] { D }, restarted.Read(B, CardB, "", s => s.BlockedIds(B)));
        var replay = Assert.Throws<SharedFriendsException>(() =>
            restarted.Execute(A, CardA, "v1.a.b.c.keep-receipt.sig", s => s.Remove(A, B)));
        Assert.Equal("friends-proof-replayed", replay.Error);
        var wrong = Assert.Throws<SharedFriendsException>(() => restarted.ValidateIdentity(A, "cccccccccccccccccccccc"));
        Assert.Equal("friends-identity-conflict", wrong.Error);
        var newAction = (FriendOutcome)restarted.Execute(C, "cccccccccccccccccccccc", "v1.a.b.c.new-player.sig",
            s => s.Request(C, "C", A));
        Assert.Equal(FriendResult.Sent, newAction.Result);
    }

    [Fact]
    public void IncrementalEnrollmentRejectsGraphChangesConflictingBindingsAndChangedBase()
    {
        var existing = Path.Combine(_dir, "existing.json");
        SharedFriendAuthority.WriteSeed(existing, new FriendStore().ExportState(), new() { [A] = CardA });
        var changed = new FriendStore { AutoTagTeam = false };
        changed.Request(A, "A", B);
        var manifest = ManifestWith("existing.json", Array.Empty<SharedFriendsImport.Resolution>(),
            Source("forbidden", changed, new() { [A] = CardB, [B] = CardA }));
        var report = Review(manifest).Report;
        Assert.Contains(report.Conflicts, c => c.Code == "incremental-identities-only");
        Assert.Contains(report.Conflicts, c => c.Code == "pilot-card-conflict");
        Assert.Contains(report.Conflicts, c => c.Code == "card-pilot-diverged");
        var output = Path.Combine(_dir, "output.json");
        Assert.Equal(1, SharedFriendsImport.Run(new[] { "apply", manifest, output, report.ReviewSha256 }, new StringWriter()));
        Assert.False(File.Exists(output));

        manifest = ManifestWith("existing.json", Array.Empty<SharedFriendsImport.Resolution>(),
            Source("safe", new FriendStore(), new() { [B] = CardB }));
        report = Review(manifest, "safe-review").Report;
        File.AppendAllText(existing, " ");
        Assert.Equal(1, SharedFriendsImport.Run(new[] { "apply", manifest, output, report.ReviewSha256 }, new StringWriter()));
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void RegionSelectionIsAuditedKeepsDirectedConsentAndCannotOverrideIdentityOrDropBlocks()
    {
        var first = new FriendStore { AutoTagTeam = false };
        first.Request(A, "A", B);
        var second = new FriendStore { AutoTagTeam = false };
        second.Request(B, "B", A);
        var cards = new Dictionary<uint, string> { [A] = CardA, [B] = CardB };
        var one = Source("one", first, cards);
        var two = Source("two", second, cards);
        SharedFriendsImport.Resolution Pick(uint pilot, int region) => new(pilot, region, "Operators reviewed consent and selected this regional snapshot.");
        var manifest = ManifestWith(null, new[] { Pick(A, 0), Pick(B, 0) }, one, two);
        var (status, report) = Review(manifest);
        Assert.Equal(0, status);
        Assert.Empty(report.Conflicts);
        Assert.Equal(2, report.Resolutions.Count);
        Assert.Contains(report.ReviewedConflicts, c => c.Code == "overlapping-history-conflict");
        Assert.Contains(report.ReviewedConflicts, c => c.Code == "reviewed-region-list");
        Assert.Equal(0, report.Friendships);
        Assert.Equal(1, report.Pending);
        var output = Path.Combine(_dir, "resolved.json");
        Assert.Equal(0, SharedFriendsImport.Run(new[] { "apply", manifest, output, report.ReviewSha256 }, new StringWriter()));
        var cfg = new CardServerConfig();
        cfg.Friends.Shared.Mode = "authority";
        cfg.Friends.Shared.StateFile = output;
        var authority = new SharedFriendAuthority(Options.Create(cfg));
        var incoming = (FriendPage)authority.Read(B, CardB, "", s => s.List(B, new FriendQuery { Tab = "incoming" }));
        Assert.Equal(A, Assert.Single(incoming.Items).PilotId);

        manifest = ManifestWith(null, new[] { Pick(A, 1), Pick(B, 1) }, one, two);
        var unreviewedOutput = Path.Combine(_dir, "unreviewed-selection.json");
        Assert.Equal(1, SharedFriendsImport.Run(new[] { "apply", manifest, unreviewedOutput, report.ReviewSha256 }, new StringWriter()));
        Assert.False(File.Exists(unreviewedOutput));
        manifest = ManifestWith(null, new[] { Pick(A, 0), Pick(B, 1) }, one, two);
        Assert.Contains(Review(manifest, "disagree").Report.Conflicts, c => c.Code == "consent-conflict");
        var blocked = new FriendStore();
        blocked.Block(B, A);
        two = Source("two", blocked, cards);
        manifest = ManifestWith(null, new[] { Pick(A, 0), Pick(B, 0) }, one, two);
        Assert.Contains(Review(manifest, "blocked-selection").Report.Conflicts, c => c.Code == "block-link-conflict");
        manifest = ManifestWith(null, new[] { Pick(A, 1), Pick(B, 1) }, one, two);
        var preserved = Review(manifest, "preserve-block").Report;
        Assert.Empty(preserved.Conflicts);
        Assert.Equal(0, preserved.Pending);
        Assert.Equal(1, preserved.Blocks);
        two = Source("two", new FriendStore(), new() { [A] = CardB, [B] = CardA });
        manifest = ManifestWith(null, new[] { Pick(A, 0), Pick(B, 0) }, one, two);
        Assert.Contains(Review(manifest, "identity-still-refused").Report.Conflicts, c => c.Code == "pilot-card-conflict");
    }

    [Theory]
    [InlineData(-1, "reviewed")]
    [InlineData(2, "reviewed")]
    [InlineData(0, "")]
    public void InvalidRegionSelectionCannotCreateReviewOrSeed(int source, string reason)
    {
        var one = Source("one", new FriendStore(), new() { [A] = CardA });
        var manifest = ManifestWith(null, new[] { new SharedFriendsImport.Resolution(A, source, reason) }, one);
        var output = Path.Combine(_dir, "invalid-review.json");
        Assert.Equal(1, SharedFriendsImport.Run(new[] { "review", manifest, output }, new StringWriter()));
        Assert.False(File.Exists(output));
    }
}
