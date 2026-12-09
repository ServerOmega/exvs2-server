using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Common.Friends;

internal sealed record CachedFriendsQuery(uint PilotId, string Tab, int Page, int PageSize, string Q, string Sort, string Dir);
internal sealed record CachedFriendsRead(DateTimeOffset CachedAtUtc, int CacheAgeSeconds, int CacheMaxAgeSeconds,
    CachedFriendsQuery CachedFor, JsonElement CachedPage);

/// <summary>Private outage-only snapshots, never authoritative data or authorization. No disk persistence.</summary>
public sealed class SharedFriendReadCache(IOptions<CardServerConfig> options, TimeProvider? clock = null)
{
    private sealed record Entry(byte[] Bytes, CachedFriendsQuery Query, DateTimeOffset At, long Timestamp);
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private long _generation;
    private int _bytes;

    internal long Generation { get { lock (_gate) return _generation; } }

    internal void Invalidate()
    {
        lock (_gate)
        {
            _generation++;
            _entries.Clear();
            _bytes = 0;
        }
    }

    internal string Key(string card, string caller, string pathAndQuery)
    {
        var cfg = options.Value;
        // Configuration/credential changes cannot expose snapshots obtained under another authority or policy.
        return ServerInfinite.Matchmaking.PilotProof.BodyHash(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            card, caller, pathAndQuery, cfg.Friends.Shared, cfg.OnlineTag.PilotProof,
            cfg.OnlineTag.ZeroIdKeysStayOutOfServerPrefixes,
            cfg.OnlineTag.TagAccess, cfg.OnlineTag.PilotProofMaxSkewSeconds,
            regionalSecret = cfg.OnlineTag.TagSecret,
            authorityKey = cfg.Friends.Shared.AuthorityKey,
        })));
    }

    internal void Store(string key, long generation, CachedFriendsQuery query, byte[] bytes)
    {
        lock (_gate)
        {
            var cfg = options.Value.Friends.Shared;
            if (generation != _generation || cfg.ReadCacheSeconds == 0 || bytes.Length > cfg.ReadCacheBytes) return;
            if (_entries.Remove(key, out var previous)) _bytes -= previous.Bytes.Length;
            while (_entries.Count >= cfg.ReadCacheEntries || _bytes + bytes.Length > cfg.ReadCacheBytes)
            {
                var oldest = _entries.MinBy(e => e.Value.Timestamp);
                _entries.Remove(oldest.Key);
                _bytes -= oldest.Value.Bytes.Length;
            }
            _entries.Add(key, new Entry(bytes.ToArray(), query, _clock.GetUtcNow(), _clock.GetTimestamp()));
            _bytes += bytes.Length;
        }
    }

    internal CachedFriendsRead? Find(string key, long generation)
    {
        lock (_gate)
        {
            var ttl = options.Value.Friends.Shared.ReadCacheSeconds;
            if (ttl == 0 || generation != _generation || !_entries.TryGetValue(key, out var entry)) return null;
            var age = _clock.GetElapsedTime(entry.Timestamp).TotalSeconds;
            if (age < 0 || age > ttl)
            {
                _entries.Remove(key);
                _bytes -= entry.Bytes.Length;
                return null;
            }
            return new(entry.At, (int)age, ttl, entry.Query, JsonSerializer.Deserialize<JsonElement>(entry.Bytes));
        }
    }
}
