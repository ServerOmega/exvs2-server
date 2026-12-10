using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Common.Friends;

public static class SharedFriends
{
    internal const string ForwardedHeader = "X-Friends-Forwarded";
    internal const int MaxResponseBytes = 1024 * 1024;
    public static bool Active(CardServerConfig cfg) => cfg.Friends.Shared.Mode != "off";

    public static bool Valid(CardServerConfig cfg)
    {
        var s = cfg.Friends.Shared;
        if (s.Mode == "off") return string.IsNullOrEmpty(s.AuthorityUrl) && string.IsNullOrEmpty(s.AuthorityKey);
        if (s.Mode is not ("gateway" or "authority") || !cfg.Friends.Enabled ||
            PilotProof.ParseMode(cfg.OnlineTag.PilotProof) == PilotProofMode.Off ||
            s.TimeoutMs is < 100 or > 30_000 || s.MaxIdentities is < 1 or > 200_000 ||
            s.MaxLiveProofs is < 2 or > 200_000 || s.MaxLiveProofsPerCard is < 1 or > 10_000 ||
            s.MaxLiveProofsPerCard >= s.MaxLiveProofs ||
            s.ReadCacheSeconds is < 0 or > 300 ||
            s.ReadCacheEntries is < 1 or > 2000 || s.ReadCacheBytes is < 1024 or > 64 * 1024 * 1024) return false;
        if (s.Mode == "authority")
            return string.IsNullOrEmpty(s.AuthorityUrl) && string.IsNullOrEmpty(s.AuthorityKey) &&
                TagAccess.Parse(cfg.OnlineTag.TagAccess) != TagAccessMode.LegacyOnly &&
                s.GatewayKeyIds.Count is > 0 and <= 100 && s.GatewayKeyIds.All(k => !string.IsNullOrWhiteSpace(k)) &&
                !string.IsNullOrWhiteSpace(s.StateFile) &&
                !string.Equals(Path.GetFullPath(s.StateFile),
                    Path.GetFullPath(string.IsNullOrWhiteSpace(cfg.Friends.StateFile) ? "friends.json" : cfg.Friends.StateFile),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        return Uri.TryCreate(s.AuthorityUrl, UriKind.Absolute, out var u) &&
            (u.Scheme == "https" || (s.AllowHttpLoopback && u.Scheme == "http" && u.IsLoopback)) &&
            u.AbsolutePath == "/" && string.IsNullOrEmpty(u.Query) && string.IsNullOrEmpty(u.Fragment) &&
            string.IsNullOrEmpty(u.UserInfo) && TagKeyStore.LooksLikeKey(s.AuthorityKey);
    }
}

public sealed class SharedFriendsException(string error, string message, int status = 409) : Exception(message)
{
    public string Error { get; } = error;
    public int Status { get; } = status;
}

/// <summary>One writer, one atomically replaced snapshot: identities, replay barriers and relationships commit together.</summary>
public sealed class SharedFriendAuthority
{
    private sealed class State
    {
        [JsonRequired]
        public int Version { get; set; } = 1;
        [JsonRequired]
        public Dictionary<uint, string> Identities { get; set; } = new();
        [JsonRequired]
        public Dictionary<string, long> Proofs { get; set; } = new();
        [JsonRequired]
        public string Friends { get; set; } = new FriendStore().ExportState();
    }

    private readonly object _gate = new();
    private readonly CardServerConfig _cfg;
    private State _state = new();
    private FriendStore _friends = new();
    private readonly Dictionary<string, uint> _pilots = new();
    private readonly string _path;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public SharedFriendAuthority(IOptions<CardServerConfig> options)
    {
        _cfg = options.Value;
        _path = _cfg.Friends.Shared.StateFile;
        if (_cfg.Friends.Shared.Mode != "authority") return;
        if (File.Exists(_path))
            _state = JsonSerializer.Deserialize<State>(File.ReadAllText(_path), Json)
                ?? throw new JsonException("Missing shared friends state; restore the reviewed backup.");
        if (_state.Version != 1) throw new JsonException("Unsupported shared friends state version.");
        // Validate before serving; corrupt state must never silently become an empty authority.
        _friends = Configure(FriendStore.FromState(_state.Friends));
        foreach (var (pilot, card) in _state.Identities)
            if (pilot == 0 || string.IsNullOrWhiteSpace(card) || !_pilots.TryAdd(card, pilot))
                throw new JsonException("Conflicting shared friends identities; review migration.");
    }

    internal object Execute(uint pilot, string card, string proof, Func<FriendStore, object> action)
    {
        lock (_gate)
        {
            ValidateIdentity(pilot, card);

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var receipts = _state.Proofs.Where(p => p.Value >= now).ToDictionary(p => p.Key, p => p.Value);
            // The verified proof signs path, body and nonce. Keep its barrier across restarts for the full valid window.
            var receipt = card + "|" + proof.Trim().Split('.')[4];
            if (receipts.ContainsKey(receipt))
                throw new SharedFriendsException("friends-proof-replayed", "This signed operation was already consumed. Refresh the list before making a new choice.");
            if (receipts.Keys.Count(key => key.StartsWith(card + "|", StringComparison.Ordinal)) >= _cfg.Friends.Shared.MaxLiveProofsPerCard)
                throw new SharedFriendsException("friends-card-proof-limit", "This card has reached its live action limit. Wait for the proof window to expire and refresh before choosing another action.", 503);
            if (receipts.Count >= _cfg.Friends.Shared.MaxLiveProofs)
                throw new SharedFriendsException("friends-proof-limit", "The friends authority is busy; refresh later.", 503);
            var skew = Math.Clamp(_cfg.OnlineTag.PilotProofMaxSkewSeconds, 30, 3600);
            receipts.Add(receipt, now + 2L * skew);

            var candidate = Configure(FriendStore.FromState(_state.Friends));
            var result = action(candidate);
            var next = new State
            {
                Identities = new(_state.Identities) { [pilot] = card },
                Proofs = receipts,
                Friends = candidate.ExportState(),
            };
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            var tmp = _path + ".tmp";
            using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, next, Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, _path, overwrite: true);
            _state = next;
            _friends = candidate;
            _pilots[card] = pilot;
            return result;
        }
    }

    internal void ValidateIdentity(uint pilot, string card)
    {
        lock (_gate)
        {
            if (_state.Identities.TryGetValue(pilot, out var owner) && owner != card)
                throw new SharedFriendsException("friends-identity-conflict", "This pilot ID belongs to another card. Reviewed identity migration is required.");
            if (_pilots.TryGetValue(card, out var existing) && existing != pilot)
                throw new SharedFriendsException("friends-identity-diverged", "This card has a different pilot ID on the authority. Reviewed identity migration is required.");
            if (owner is null && _cfg.Friends.Shared.RequireSeededIdentities)
                throw new SharedFriendsException("friends-identity-unseeded", "This card and pilot ID are not enrolled. Ask the operators to review an offline identity import.", 403);
            if (owner is null && _state.Identities.Count >= _cfg.Friends.Shared.MaxIdentities)
                throw new SharedFriendsException("friends-identity-limit", "The friends authority cannot register more identities.", 503);
        }
    }

    internal bool IsSeeded(uint pilot)
    {
        lock (_gate) return _state.Identities.ContainsKey(pilot);
    }

    internal object Read(uint pilot, string card, string proof, Func<FriendStore, object> query)
    {
        lock (_gate)
        {
            ValidateIdentity(pilot, card);
            // Legacy explicit first-use mode still commits enrollment once, not on every read.
            if (!_state.Identities.ContainsKey(pilot))
                return Execute(pilot, card, proof, query);
            return query(_friends);
        }
    }

    private FriendStore Configure(FriendStore store)
    {
        store.AutoTagTeam = false;
        store.MaxFriends = Math.Max(1, _cfg.Friends.MaxFriends);
        store.MaxBlocked = Math.Max(1, _cfg.Friends.MaxBlocked);
        store.MaxOutgoing = Math.Max(1, _cfg.Friends.MaxOutgoingRequests);
        store.MaxIncoming = Math.Max(1, _cfg.Friends.MaxIncomingRequests);
        store.PendingTtl = _cfg.Friends.PendingExpiryDays > 0 ? TimeSpan.FromDays(_cfg.Friends.PendingExpiryDays) : null;
        return store;
    }

    internal static (string Friends, Dictionary<uint, string> Identities) InspectSeed(string json)
    {
        var state = JsonSerializer.Deserialize<State>(json, Json) ?? throw new JsonException("Missing authority state.");
        if (state.Version != 1 || state.Identities is null || state.Proofs is null)
            throw new JsonException("Invalid authority state.");
        _ = FriendStore.FromState(state.Friends);
        if (state.Identities.Any(p => p.Key == 0 || !ServerInfinite.HubPass.HubPassCrypto.IsPassId(p.Value)) ||
            state.Identities.Values.Distinct(StringComparer.Ordinal).Count() != state.Identities.Count)
            throw new JsonException("Conflicting authority identities.");
        return (state.Friends, state.Identities);
    }

    internal static void WriteSeed(string path, string friends, Dictionary<uint, string> identities, string? existingState = null)
    {
        _ = FriendStore.FromState(friends);
        var state = existingState is null ? new State() :
            JsonSerializer.Deserialize<State>(existingState, Json) ?? throw new JsonException("Missing authority state.");
        if (existingState is not null)
        {
            var existing = InspectSeed(existingState);
            if (existing.Friends != friends || existing.Identities.Any(p =>
                !identities.TryGetValue(p.Key, out var card) || card != p.Value))
                throw new InvalidDataException("Incremental enrollment cannot modify existing identities or friends.");
        }
        state.Friends = friends;
        state.Identities = identities;
        // A seed is a new offline artifact, never an update/merge of a live authority.
        var tmp = path + ".seed-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, state, Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: false);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }
}

/// <summary>Native unsigned card-server calls cannot safely impersonate proof-bound Client cards.</summary>
public sealed class ProofRequiredFriendClient : IFriendClient
{
    private static Exception Error() => new InvalidOperationException(
        "Shared friends requires an end-to-end card proof. Use a proof-capable Client; unsigned native card-server friends are not supported in shared mode.");
    public Task<FriendOutcome> RequestAsync(uint from, string fromName, uint to, string source, CancellationToken ct = default) => throw Error();
    public Task<IReadOnlyList<FriendOutcome>> AcceptAsync(uint by, string byName, IReadOnlyList<uint> others, CancellationToken ct = default) => throw Error();
    public Task<IReadOnlyList<FriendOutcome>> DeclineAsync(uint by, IReadOnlyList<uint> others, CancellationToken ct = default) => throw Error();
    public Task<IReadOnlyList<FriendOutcome>> RemoveAsync(uint by, IReadOnlyList<uint> others, bool deleteTagTeams, CancellationToken ct = default) => throw Error();
    public Task<IReadOnlyList<FriendOutcome>> BlockAsync(uint by, IReadOnlyList<uint> targets, string source, bool deleteTagTeams, CancellationToken ct = default) => throw Error();
    public Task<IReadOnlyList<FriendOutcome>> UnblockAsync(uint by, IReadOnlyList<uint> targets, CancellationToken ct = default) => throw Error();
    public Task<FriendPage> ListAsync(uint pilot, FriendQuery query, CancellationToken ct = default) => throw Error();
    public Task<IReadOnlyList<uint>> BlockedIdsAsync(uint pilot, int max, CancellationToken ct = default) => throw Error();
    public Task<IReadOnlyList<uint>> PlayedAsync(uint self, IReadOnlyList<uint> others, CancellationToken ct = default) => throw Error();
}
