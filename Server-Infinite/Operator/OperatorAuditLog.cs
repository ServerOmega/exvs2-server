using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;

namespace ServerInfinite.Operator;

/// <summary>One thing an operator did: who, when, what, to whom, and details (secrets already masked by the caller).</summary>
public sealed record OperatorAuditEntry(DateTime Utc, string Who, string Action, string Target, string Detail);

/// <summary>
/// [2026-12-17 server accounts] Operator audit log: every account change, player action, ban and settings change, with
/// who did it and when. The last <see cref="Keep"/> entries stay in memory for the admin's Audit log page; every entry is
/// also appended to Data/operator-audit.log (JSON lines, owner-only on Linux/macOS) by a background writer, so the
/// request that made the change never waits on the disk. Never holds passwords, setup codes or other secrets.
/// </summary>
public sealed class OperatorAuditLog : IDisposable
{
    public const int Keep = 1000;
    private readonly ConcurrentQueue<OperatorAuditEntry> _recent = new();
    private readonly Channel<OperatorAuditEntry> _pending = Channel.CreateBounded<OperatorAuditEntry>(new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly string? _path;
    private readonly Func<DateTime> _now;
    private readonly Task _writer;

    public OperatorAuditLog(string? path, Func<DateTime>? now = null)
    {
        _path = path is null ? null : Path.GetFullPath(path);
        _now = now ?? (() => DateTime.UtcNow);
        LoadTail();
        _writer = _path is null ? Task.CompletedTask : Task.Run(WriteLoop);
    }

    public static OperatorAuditLog InMemory() => new(null);

    public void Add(string who, string action, string target = "", string detail = "")
    {
        var e = new OperatorAuditEntry(_now(), Clip(who, 40), Clip(action, 60), Clip(target, 120), Clip(detail, 600));
        _recent.Enqueue(e);
        while (_recent.Count > Keep && _recent.TryDequeue(out _)) { }
        if (_path is not null) _pending.Writer.TryWrite(e);
    }

    /// <summary>Newest first.</summary>
    public List<OperatorAuditEntry> Recent(int max = 200, string? search = null)
    {
        IEnumerable<OperatorAuditEntry> q = _recent.ToArray().Reverse();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim();
            q = q.Where(e => e.Who.Contains(s, StringComparison.OrdinalIgnoreCase) || e.Action.Contains(s, StringComparison.OrdinalIgnoreCase)
                             || e.Target.Contains(s, StringComparison.OrdinalIgnoreCase) || e.Detail.Contains(s, StringComparison.OrdinalIgnoreCase));
        }
        return q.Take(Math.Clamp(max, 1, Keep)).ToList();
    }

    private static string Clip(string? s, int n)
    {
        var v = (s ?? "").Replace('\n', ' ').Replace('\r', ' ');
        return v.Length > n ? v[..n] : v;
    }

    private void LoadTail()
    {
        if (_path is null || !File.Exists(_path)) return;
        try
        {
            foreach (var line in File.ReadLines(_path).TakeLast(Keep))
                if (JsonSerializer.Deserialize<OperatorAuditEntry>(line) is { } e) _recent.Enqueue(e);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    private async Task WriteLoop()
    {
        await foreach (var e in _pending.Reader.ReadAllAsync())
        {
            try
            {
                var dir = Path.GetDirectoryName(_path!)!;
                Directory.CreateDirectory(dir);
                var isNew = !File.Exists(_path);
                await File.AppendAllTextAsync(_path!, JsonSerializer.Serialize(e) + "\n");
                if (isNew && !OperatingSystem.IsWindows()) File.SetUnixFileMode(_path!, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Waits for queued entries to reach the file (shutdown and tests).</summary>
    public void Flush(TimeSpan? timeout = null)
    {
        _pending.Writer.TryComplete();
        try { _writer.Wait(timeout ?? TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
    }

    public void Dispose() => Flush();
}
