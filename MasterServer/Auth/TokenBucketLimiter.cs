namespace Exvs2.Master.Auth;

/// <summary>Per-key token bucket (key = client address or server id): <c>perMinute</c> refill, <c>burst</c> capacity.</summary>
public sealed class TokenBucketLimiter
{
    private sealed class Bucket { public double Tokens; public DateTime At; }

    private readonly object _gate = new();
    private readonly Dictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);
    private readonly Func<DateTime> _now;
    private DateTime _lastPrune;

    public TokenBucketLimiter(int perMinute, int burst, Func<DateTime>? now = null)
    {
        PerMinute = Math.Max(1, perMinute);
        Burst = Math.Max(1, burst);
        _now = now ?? (() => DateTime.UtcNow);
        _lastPrune = _now();
    }

    public int PerMinute { get; }
    public int Burst { get; }

    public bool TryTake(string key, double cost = 1)
    {
        var now = _now();
        lock (_gate)
        {
            if (now - _lastPrune > TimeSpan.FromMinutes(5))
            {
                var full = TimeSpan.FromMinutes(Burst / (double)PerMinute);
                foreach (var k in _buckets.Where(kv => now - kv.Value.At > full).Select(kv => kv.Key).ToList()) _buckets.Remove(k);
                _lastPrune = now;
            }
            if (!_buckets.TryGetValue(key, out var b)) _buckets[key] = b = new Bucket { Tokens = Burst, At = now };
            var refill = (now - b.At).TotalMinutes * PerMinute;
            if (refill > 0) { b.Tokens = Math.Min(Burst, b.Tokens + refill); b.At = now; }
            if (b.Tokens < cost) return false;
            b.Tokens -= cost;
            return true;
        }
    }

    /// <summary>True when the key has no tokens left (for "too many failures" checks without spending one).</summary>
    public bool IsEmpty(string key)
    {
        var now = _now();
        lock (_gate)
        {
            if (!_buckets.TryGetValue(key, out var b)) return false;
            var tokens = Math.Min(Burst, b.Tokens + Math.Max(0, (now - b.At).TotalMinutes * PerMinute));
            return tokens < 1;
        }
    }
}
