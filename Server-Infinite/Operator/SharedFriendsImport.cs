using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ServerInfinite.Common.Friends;
using ServerInfinite.HubPass;
using ServerInfinite.Matchmaking;

namespace ServerInfinite.Operator;

/// <summary>Offline-only seed preparation from operator-verified frozen regional snapshots. Never merges a live authority.</summary>
public static class SharedFriendsImport
{
    private const int MaxFileBytes = 32 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private sealed class Manifest
    {
        [JsonRequired] public int Version { get; set; }
        [JsonRequired] public List<Source> Sources { get; set; } = new();
        public string? ExistingAuthorityFile { get; set; }
        public List<Resolution> KeepRegionLists { get; set; } = new();
    }

    private sealed class Source
    {
        [JsonRequired] public string FriendsFile { get; set; } = "";
        [JsonRequired] public string BindingsFile { get; set; } = "";
    }

    private sealed class Friends
    {
        [JsonRequired] public int Version { get; set; }
        [JsonRequired] public List<FriendLink> Links { get; set; } = new();
        [JsonRequired] public List<FriendBlock> Blocks { get; set; } = new();
        [JsonRequired] public Dictionary<uint, string> Names { get; set; } = new();
    }

    public sealed record Conflict(string Code, int Source, uint? PilotId = null, uint? OtherPilotId = null);
    public sealed record Resolution(uint PilotId, int Source, string Reason);
    public sealed record Report(string ReviewSha256, int SourceCount, int Identities, int Friendships, int Pending, int Blocks,
        IReadOnlyList<Conflict> Conflicts, IReadOnlyList<Resolution> Resolutions, int ExistingIdentities,
        IReadOnlyList<Conflict> ReviewedConflicts);
    private sealed record Plan(Report Report, Friends Friends, Dictionary<uint, string> Identities, string? ExistingState);
    private sealed record Regional(Friends Friends, HashSet<uint> BoundPilots);

    public static int Run(string[] args, TextWriter output)
    {
        if (args.Length != 3 && args.Length != 4)
        {
            output.WriteLine("Usage: Server-Infinite friends-import review MANIFEST REPORT | apply MANIFEST NEW_STATE REVIEW_SHA256");
            return 2;
        }
        try
        {
            var plan = Prepare(args[1]);
            if (args[0] == "review" && args.Length == 3)
            {
                // Contains private conflict references: keep this report local, never paste it into a PR.
                WriteNew(args[2], stream => JsonSerializer.Serialize(stream, plan.Report, Json));
                output.WriteLine($"Reviewed {plan.Report.SourceCount} source(s): {plan.Report.Identities} identities, " +
                    $"{plan.Report.Friendships} friendships, {plan.Report.Pending} pending, {plan.Report.Blocks} blocks, " +
                    $"{plan.Report.Conflicts.Count} conflict(s). Review SHA-256: {plan.Report.ReviewSha256}");
                return plan.Report.Conflicts.Count == 0 ? 0 : 1;
            }
            if (args[0] == "apply" && args.Length == 4)
            {
                if (!string.Equals(args[3], plan.Report.ReviewSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Inputs changed or the review fingerprint does not match; review again.");
                if (plan.Report.Conflicts.Count > 0)
                    throw new InvalidDataException("Conflicts remain; no seed was written. Resolve them in reviewed offline source copies.");
                // A new file only. An existing authority, source, or report can never be overwritten.
                var friends = plan.ExistingState is null ? JsonSerializer.Serialize(plan.Friends, Json) :
                    SharedFriendAuthority.InspectSeed(plan.ExistingState).Friends;
                SharedFriendAuthority.WriteSeed(args[2], friends, plan.Identities, plan.ExistingState);
                output.WriteLine("New seed committed. Source files unchanged. Keep it offline until all operators approve migration.");
                return 0;
            }
            output.WriteLine("Invalid friends-import command.");
            return 2;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
        {
            // Do not echo file paths, card bindings, contact identifiers or JSON payloads from parser exceptions.
            output.WriteLine("Import refused (" + ex.GetType().Name + "). Check the private conflict report, inputs, review fingerprint and new output path.");
            return 1;
        }
    }

    private static Plan Prepare(string manifestPath)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long totalBytes = 0;
        byte[] Read(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            totalBytes += stream.Length;
            if (stream.Length > MaxFileBytes || totalBytes > 128L * 1024 * 1024)
                throw new InvalidDataException("Migration input is too large.");
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var bytes = buffer.ToArray();
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
            return bytes;
        }
        var manifest = JsonSerializer.Deserialize<Manifest>(Read(manifestPath), Json)
            ?? throw new JsonException("Missing manifest.");
        if (manifest.Version != 1 || manifest.Sources is null || manifest.Sources.Count is < 1 or > 100 ||
            manifest.KeepRegionLists is null)
            throw new InvalidDataException("Unsupported migration manifest.");
        var root = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        var identities = new Dictionary<uint, string>();
        var cards = new Dictionary<string, uint>(StringComparer.Ordinal);
        var conflicts = new List<Conflict>();
        var reviewedConflicts = new List<Conflict>();
        string? existingState = null;
        if (manifest.ExistingAuthorityFile is not null)
        {
            existingState = Encoding.UTF8.GetString(Read(Path.GetFullPath(manifest.ExistingAuthorityFile, root)));
            foreach (var (pilot, card) in SharedFriendAuthority.InspectSeed(existingState).Identities)
            {
                identities.Add(pilot, card);
                cards.Add(card, pilot);
            }
        }
        var existingIdentities = identities.Count;
        var links = new Dictionary<(uint, uint), FriendLink>();
        var blocks = new Dictionary<(uint, uint), FriendBlock>();
        var names = new Dictionary<uint, string>();
        var histories = new Dictionary<uint, string>();
        var regions = new List<Regional>();
        for (var index = 0; index < manifest.Sources.Count; index++)
        {
            var source = manifest.Sources[index] ?? throw new JsonException("Missing source.");
            var bytes = Read(Path.GetFullPath(source.FriendsFile, root));
            var text = Encoding.UTF8.GetString(bytes);
            _ = FriendStore.FromState(text);
            var friends = JsonSerializer.Deserialize<Friends>(bytes, Json) ?? throw new JsonException("Missing friends.");
            using var bindings = JsonDocument.Parse(Read(Path.GetFullPath(source.BindingsFile, root)));
            if (!bindings.RootElement.TryGetProperty("pilotBindings", out var map) || map.ValueKind != JsonValueKind.Object)
                throw new JsonException("Verified card binding snapshot required.");
            var local = new HashSet<uint>();
            foreach (var binding in map.EnumerateObject())
            {
                if (!uint.TryParse(binding.Name, out var pilot) || pilot == 0 || !local.Add(pilot) ||
                    binding.Value.ValueKind != JsonValueKind.Object ||
                    !binding.Value.TryGetProperty("passId", out var pass) || pass.ValueKind != JsonValueKind.String ||
                    !HubPassCrypto.IsPassId(pass.GetString()) || !binding.Value.TryGetProperty("boundUtc", out var bound) ||
                    bound.ValueKind != JsonValueKind.String || !bound.TryGetDateTimeOffset(out _))
                    throw new JsonException("Invalid verified binding.");
                var card = pass.GetString()!;
                if (identities.TryGetValue(pilot, out var previous) && previous != card)
                    conflicts.Add(new("pilot-card-conflict", index, pilot));
                if (cards.TryGetValue(card, out var previousPilot) && previousPilot != pilot)
                    conflicts.Add(new("card-pilot-diverged", index, pilot, previousPilot));
                identities.TryAdd(pilot, card);
                cards.TryAdd(card, pilot);
            }
            regions.Add(new(friends, local));
            if (existingState is not null && (friends.Links.Count != 0 || friends.Blocks.Count != 0 || friends.Names.Count != 0))
                conflicts.Add(new("incremental-identities-only", index));

            foreach (var pilot in local)
            {
                // Compare entire consent/block history for overlapping owners, including ABSENCE.
                // This stops a naive union from resurrecting an edge removed on another region.
                var history = JsonSerializer.Serialize(new
                {
                    links = friends.Links.Where(l => l.A == pilot || l.B == pilot)
                        .OrderBy(l => l.A).ThenBy(l => l.B).Select(l => new { l.A, l.B, l.State, l.RequestedBy }),
                    blocks = friends.Blocks.Where(b => b.By == pilot || b.Target == pilot)
                        .OrderBy(b => b.By).ThenBy(b => b.Target).Select(b => new { b.By, b.Target }),
                }, Json);
                if (histories.TryGetValue(pilot, out var prior) && prior != history)
                {
                    var conflict = new Conflict("overlapping-history-conflict", index, pilot);
                    if (manifest.KeepRegionLists.Any(r => r is not null && r.PilotId == pilot))
                        reviewedConflicts.Add(conflict);
                    else conflicts.Add(conflict);
                }
                histories.TryAdd(pilot, history);
            }
            foreach (var link in friends.Links)
            {
                link.TagCode = null; // Regional team credentials are not friends-authority data.
                var pair = (link.A, link.B);
                links.TryAdd(pair, link);
            }
            foreach (var block in friends.Blocks)
                blocks.TryAdd((block.By, block.Target), block);
            foreach (var (pilot, name) in friends.Names)
                if (local.Contains(pilot)) names.TryAdd(pilot, TagInviteStore.CleanName(name));
        }

        var selections = new Dictionary<uint, Resolution>();
        foreach (var resolution in manifest.KeepRegionLists)
        {
            if (resolution is null || resolution.Source < 0 || resolution.Source >= regions.Count ||
                !regions[resolution.Source].BoundPilots.Contains(resolution.PilotId) ||
                string.IsNullOrWhiteSpace(resolution.Reason) || resolution.Reason.Length > 500 ||
                !selections.TryAdd(resolution.PilotId, resolution))
                throw new JsonException("Invalid or duplicate reviewed region selection.");
        }
        if (existingState is not null && selections.Count > 0)
            conflicts.Add(new("incremental-resolution-not-allowed", -1));
        foreach (var pair in links.Keys.ToArray())
        {
            var choices = new List<FriendLink?>();
            foreach (var pilot in new[] { pair.Item1, pair.Item2 })
                if (selections.TryGetValue(pilot, out var selection))
                    choices.Add(regions[selection.Source].Friends.Links.SingleOrDefault(l => l.A == pair.Item1 && l.B == pair.Item2));
            if (choices.Count == 0)
                choices.AddRange(regions.SelectMany(r => r.Friends.Links).Where(l => l.A == pair.Item1 && l.B == pair.Item2));
            var chosen = choices[0];
            bool SameConsent(FriendLink? other) => chosen is null ? other is null :
                other is not null && chosen.State == other.State && chosen.RequestedBy == other.RequestedBy;
            if (!choices.All(SameConsent))
                conflicts.Add(new("consent-conflict", -1, pair.Item1, pair.Item2));
            else
            {
                if (selections.ContainsKey(pair.Item1) || selections.ContainsKey(pair.Item2))
                    reviewedConflicts.Add(new("reviewed-region-list", -1, pair.Item1, pair.Item2));
                if (chosen is null) links.Remove(pair);
                else links[pair] = chosen;
            }
        }
        // A region preference never discards a block. Any selected link crossing one still needs explicit review.
        foreach (var link in links.Values)
        {
            if (!identities.ContainsKey(link.A) || !identities.ContainsKey(link.B))
                conflicts.Add(new("missing-proven-identity", -1, link.A, link.B));
            if (blocks.ContainsKey((link.A, link.B)) || blocks.ContainsKey((link.B, link.A)))
                conflicts.Add(new("block-link-conflict", -1, link.A, link.B));
        }
        foreach (var block in blocks.Values)
            if (!identities.ContainsKey(block.By) || !identities.ContainsKey(block.Target))
                conflicts.Add(new("missing-proven-identity", -1, block.By, block.Target));
        var result = existingState is not null
            ? JsonSerializer.Deserialize<Friends>(SharedFriendAuthority.InspectSeed(existingState).Friends, Json)!
            : new Friends
        {
            Version = 1, Links = links.Values.ToList(), Blocks = blocks.Values.ToList(), Names = names,
        };
        var report = new Report(Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), manifest.Sources.Count,
            identities.Count, result.Links.Count(l => l.State == FriendLinkState.Friends),
            result.Links.Count(l => l.State == FriendLinkState.Pending), result.Blocks.Count, conflicts,
            manifest.KeepRegionLists, existingIdentities, reviewedConflicts);
        return new(report, result, identities, existingState);
    }

    private static void WriteNew(string path, Action<Stream> write)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        write(stream);
        stream.Flush(flushToDisk: true);
    }
}
