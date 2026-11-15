using System.Text.Json;
using System.Text.Json.Serialization;
using ServerInfinite.Matchmaking;

namespace ServerInfinite.Lobbies;

/// <summary>
/// [exvs2-lobbies 2026-11-15] Card-server side record of friend requests and blocks that came from the game.
/// The matchmaker owns friendships; when it is unreachable (or still on an older build without /tag/friends) the
/// request is kept here and retried on the next RegisterOption / card insert, so a results-screen request is never
/// lost. Also caches the last block list seen per card for LoadCard when the matchmaker does not answer in time.
/// JSON file, atomic writes, thread-safe. Wire pilot ids and player names only (no card secrets).
/// </summary>
public sealed class FriendOutbox
{
    public const int MaxEntries = 1000;
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public sealed class Entry
    {
        /// <summary>request | block</summary>
        public string Op { get; set; } = "request";
        public uint From { get; set; }
        public string FromName { get; set; } = "";
        public uint To { get; set; }
        public DateTime CreatedUtc { get; set; }
        public int Attempts { get; set; }
        public string? LastError { get; set; }
    }

    private sealed class Snapshot
    {
        public List<Entry> Pending { get; set; } = new();
        public Dictionary<uint, uint[]> BlockedCache { get; set; } = new();
    }

    private readonly object _gate = new();
    private readonly SemaphoreSlim _flush = new(1, 1);
    private readonly string? _path;
    private readonly List<Entry> _pending = new();
    private readonly Dictionary<uint, uint[]> _blockedCache = new();

    public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    public FriendOutbox(string? path = null)
    {
        _path = string.IsNullOrWhiteSpace(path) ? null : path;
        if (_path == null || !File.Exists(_path)) return;
        try
        {
            var s = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(_path), JsonOpts);
            if (s?.Pending != null) _pending.AddRange(s.Pending.Where(e => e.From != 0 && e.To != 0));
            if (s?.BlockedCache != null) foreach (var kv in s.BlockedCache) _blockedCache[kv.Key] = kv.Value ?? Array.Empty<uint>();
        }
        catch (Exception)
        {
            // corrupt: start empty
        }
    }

    public int Count { get { lock (_gate) return _pending.Count; } }

    public IReadOnlyList<Entry> PendingEntries() { lock (_gate) return _pending.Select(Clone).ToList(); }

    public void Enqueue(string op, uint from, string fromName, uint to, string? error = null)
    {
        lock (_gate)
        {
            // the same op for the same pair is kept once
            if (_pending.Any(e => e.Op == op && e.From == from && e.To == to)) return;
            _pending.Add(new Entry { Op = op, From = from, FromName = fromName ?? "", To = to, CreatedUtc = UtcNow(), LastError = Short(error) });
            while (_pending.Count > MaxEntries) _pending.RemoveAt(0);
            Persist();
        }
    }

    public void CacheBlocked(uint pilot, IReadOnlyList<uint> ids)
    {
        lock (_gate)
        {
            var arr = ids.ToArray();
            if (_blockedCache.TryGetValue(pilot, out var old) && old.SequenceEqual(arr)) return;
            if (arr.Length == 0) _blockedCache.Remove(pilot); else _blockedCache[pilot] = arr;
            Persist();
        }
    }

    public IReadOnlyList<uint> CachedBlocked(uint pilot)
    {
        lock (_gate)
        {
            var list = _blockedCache.TryGetValue(pilot, out var c) ? c.ToList() : new List<uint>();
            // blocks still waiting in the outbox count too
            foreach (var e in _pending.Where(e => e.Op == "block" && e.From == pilot && !list.Contains(e.To))) list.Insert(0, e.To);
            return list;
        }
    }

    /// <summary>
    /// Send everything pending. An entry is dropped when the matchmaker answered (any result, including a refusal) or
    /// when it is older than <see cref="MaxAge"/>; it stays when the call failed (network / old matchmaker).
    /// Returns (sent, left).
    /// </summary>
    public async Task<(int Sent, int Left)> FlushAsync(IFriendClient client, Action<string>? log = null, CancellationToken ct = default)
    {
        if (Count == 0) return (0, 0);
        if (!await _flush.WaitAsync(0, ct)) return (0, Count);   // another flush is running
        try
        {
            List<Entry> work;
            lock (_gate)
            {
                var now = UtcNow();
                var expired = _pending.RemoveAll(e => now - e.CreatedUtc > MaxAge);
                if (expired > 0) { log?.Invoke($"friends outbox: dropped {expired} request(s) older than {MaxAge.TotalDays:0} days"); Persist(); }
                work = _pending.ToList();
            }
            var sent = 0;
            foreach (var e in work)
            {
                try
                {
                    FriendResult r;
                    if (e.Op == "block")
                        r = (await client.BlockAsync(e.From, new[] { e.To }, "game", false, ct)).FirstOrDefault()?.Result ?? FriendResult.RefusedInvalid;
                    else
                        r = (await client.RequestAsync(e.From, e.FromName, e.To, "game", ct)).Result;
                    lock (_gate) { _pending.Remove(e); Persist(); }
                    sent++;
                    log?.Invoke($"friends outbox: {e.Op} {e.From} -> {e.To} delivered: {r}");
                }
                catch (Exception ex)
                {
                    lock (_gate) { e.Attempts++; e.LastError = Short(ex.Message); Persist(); }
                    break;   // matchmaker still down: keep order, try later
                }
            }
            return (sent, Count);
        }
        finally { _flush.Release(); }
    }

    private static string? Short(string? s) => s is null ? null : s.Length > 200 ? s[..200] : s;

    private static Entry Clone(Entry e) => new()
    {
        Op = e.Op, From = e.From, FromName = e.FromName, To = e.To, CreatedUtc = e.CreatedUtc, Attempts = e.Attempts, LastError = e.LastError,
    };

    private void Persist()
    {
        if (_path == null) return;
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new Snapshot
        {
            Pending = _pending.ToList(),
            BlockedCache = new Dictionary<uint, uint[]>(_blockedCache),
        }, JsonOpts));
        File.Move(tmp, _path, overwrite: true);
    }
}

/// <summary>
/// [exvs2-lobbies 2026-11-15] RegisterOption (306) from the results screen. Captured live 2026-11-15 10:52 PT:
/// mobile_user_id = sender's wire pilot id, friend_pilot_id = the partner's wire pilot id (may live on another card
/// server), ng_pilot_id = 0. Only the requester sends it; the partner sends nothing.
/// </summary>
public static class RegisterOptionLogic
{
    public sealed record Outcome(bool SenderKnown, uint SenderWire, FriendOutcome? Friend, FriendOutcome? Block, bool Queued, string? Error);

    /// <summary>
    /// Map mobile_user_id to a local card (<paramref name="localName"/> returns null when this server has no such card),
    /// then forward the friend request and / or block. A failed call is queued in <paramref name="outbox"/>.
    /// </summary>
    public static async Task<Outcome> HandleAsync(uint mobileUserId, uint friendPilotId, uint ngPilotId,
        Func<int, string?> localName, IFriendClient client, FriendOutbox? outbox, Action<string>? log = null,
        CancellationToken ct = default)
    {
        var local = PilotId.ToLocalOrUnmatched(mobileUserId);
        var name = local > 0 ? localName(local) : null;
        if (name is null)
        {
            log?.Invoke($"RegisterOption: user {mobileUserId} is not a card on this server; friend={friendPilotId} ng={ngPilotId} ignored");
            return new Outcome(false, mobileUserId, null, null, false, "unknown sender");
        }
        var self = PilotId.Wire(local);

        if (outbox != null && outbox.Count > 0)
            await outbox.FlushAsync(client, log, ct);

        FriendOutcome? friend = null, block = null;
        var queued = false;
        string? error = null;
        if (friendPilotId != 0 && friendPilotId != self)
        {
            try { friend = await client.RequestAsync(self, name, friendPilotId, "game", ct); }
            catch (Exception ex)
            {
                error = ex.Message;
                if (outbox != null) { outbox.Enqueue("request", self, name, friendPilotId, ex.Message); queued = true; }
            }
        }
        if (ngPilotId != 0 && ngPilotId != self)
        {
            try { block = (await client.BlockAsync(self, new[] { ngPilotId }, "game", false, ct)).FirstOrDefault(); }
            catch (Exception ex)
            {
                error = ex.Message;
                if (outbox != null) { outbox.Enqueue("block", self, name, ngPilotId, ex.Message); queued = true; }
            }
        }
        log?.Invoke($"RegisterOption: user {self} friend={friendPilotId}{(friend != null ? $" -> {friend.Result}" : "")}" +
                    $"{(friend?.TagTeamCreated == true ? " (online tag team created)" : "")}" +
                    $" ng={ngPilotId}{(block != null ? $" -> {block.Result}" : "")}" +
                    $"{(queued ? $" (matchmaker unreachable, queued for retry: {error})" : "")}");
        return new Outcome(true, self, friend, block, queued, error);
    }
}
