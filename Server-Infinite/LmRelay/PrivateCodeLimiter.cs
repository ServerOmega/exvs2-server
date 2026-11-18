namespace ServerInfinite.LmRelay;

/// <summary>[exvs2-lobbies 2026-11-18] Join-code guessing guard for web picks: at most <see cref="Max"/> private LM
/// checks per card per <see cref="Window"/> (each one is also a hub connection).</summary>
public sealed class PrivateCodeLimiter
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Queue<DateTime>> _hits = new(StringComparer.Ordinal);
    public int Max { get; init; } = 5;
    public TimeSpan Window { get; init; } = TimeSpan.FromMinutes(10);
    public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

    public bool TryAcquire(string key)
    {
        lock (_gate)
        {
            var now = UtcNow();
            if (!_hits.TryGetValue(key, out var q)) _hits[key] = q = new Queue<DateTime>();
            while (q.Count > 0 && now - q.Peek() >= Window) q.Dequeue();
            if (q.Count >= Max) return false;
            q.Enqueue(now);
            if (_hits.Count > 10_000)
                foreach (var k in _hits.Where(kv => kv.Value.Count == 0 || now - kv.Value.Last() >= Window).Select(kv => kv.Key).ToList()) _hits.Remove(k);
            return true;
        }
    }
}
