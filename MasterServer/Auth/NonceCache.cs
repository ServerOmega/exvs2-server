namespace Exvs2.Master.Auth;

/// <summary>Remembers (server, nonce) pairs for the signature window so a captured request cannot be replayed.</summary>
public sealed class NonceCache
{
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTime> _seen = new(StringComparer.Ordinal);
    private readonly int _max;
    private DateTime _lastPrune = DateTime.MinValue;

    public NonceCache(int max = 200_000) => _max = max;

    public int Count { get { lock (_gate) return _seen.Count; } }

    /// <summary>True the first time a nonce is offered before <paramref name="expires"/>; false for a replay (or when full).</summary>
    public bool TryUse(string serverId, string nonce, DateTime now, DateTime expires)
    {
        var k = serverId + "\n" + nonce;
        lock (_gate)
        {
            if (now - _lastPrune > TimeSpan.FromSeconds(30) || _seen.Count >= _max)
            {
                foreach (var old in _seen.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList()) _seen.Remove(old);
                _lastPrune = now;
            }
            if (_seen.TryGetValue(k, out var exp) && exp > now) return false;
            if (_seen.Count >= _max) return false;
            _seen[k] = expires;
            return true;
        }
    }
}
