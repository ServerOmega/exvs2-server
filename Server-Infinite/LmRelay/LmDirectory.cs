namespace ServerInfinite.LmRelay;

/// <summary>
/// [exvs2-lobbies 2026-11-18] Cached hub LM list. One fetch at a time (callers in between share it), reused for
/// RefreshSeconds; a failed refresh keeps the last good list, marked stale. Private LMs are dropped from it.
/// </summary>
public sealed class LmDirectory
{
    private readonly ILmHubSource _source;
    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan _maxAge;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyList<HubLm> _last = Array.Empty<HubLm>();
    private DateTime? _lastOkUtc;
    private DateTime? _lastTryUtc;
    private HubListResult? _lastResult;

    public LmDirectory(ILmHubSource source, TimeSpan maxAge, Func<DateTime>? utcNow = null)
    {
        _source = source;
        _maxAge = maxAge < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : maxAge;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public ILmHubSource Source => _source;
    public TimeSpan MaxAge => _maxAge;

    public sealed record Snapshot(bool Ok, bool Stale, IReadOnlyList<HubLm> Lms, DateTime? UpdatedUtc, HubError Error);

    /// <summary>The list, fetched again when older than <paramref name="maxAge"/> (default RefreshSeconds).</summary>
    public async Task<Snapshot> GetAsync(CancellationToken ct, TimeSpan? maxAge = null)
    {
        var age = maxAge ?? _maxAge;
        if (Fresh(age) is { } hit) return hit;
        await _gate.WaitAsync(ct);
        try
        {
            if (Fresh(age) is { } hit2) return hit2;
            var r = await _source.ListAsync(ct);
            var now = _utcNow();
            _lastTryUtc = now;
            _lastResult = r;
            if (r.Ok)
            {
                _last = r.Lms.Where(l => !l.Private).ToList();
                _lastOkUtc = now;
            }
            return Current();
        }
        finally { _gate.Release(); }
    }

    private Snapshot? Fresh(TimeSpan age)
    {
        if (_lastTryUtc is null || _utcNow() - _lastTryUtc.Value >= age) return null;
        return Current();
    }

    private Snapshot Current()
    {
        var ok = _lastResult?.Ok == true;
        return new Snapshot(ok || _lastOkUtc is not null, !ok && _lastOkUtc is not null, _last, _lastOkUtc,
            _lastResult?.Error ?? HubError.None);
    }
}
