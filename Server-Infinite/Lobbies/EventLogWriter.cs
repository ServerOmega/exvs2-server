using System.Globalization;
using System.Text;
using System.Threading.Channels;

namespace ServerInfinite.Lobbies;

/// <summary>Options for <see cref="EventLogWriter"/> (StructuredLog.* in server.json).</summary>
public sealed class EventLogOptions
{
    public string Directory { get; set; } = "./Logs/events";
    public int RetentionDays { get; set; } = 14;
    public long MaxTotalBytes { get; set; } = 200L * 1024 * 1024;
    /// <summary>Events waiting for the disk. When full, new events are dropped (counted) instead of blocking.</summary>
    public int QueueCapacity { get; set; } = 20000;
}

/// <summary>
/// [exvs2-lobbies 2026-11-17] Background JSON-lines writer. <see cref="Emit"/> only serializes and enqueues (no disk, no
/// lock held while writing); one background task appends to <c>events-YYYYMMDD.jsonl</c> (local date), flushing when
/// the queue runs empty. Rotation: a new file per day, and a new part (<c>-002</c>, ...) when one file passes a quarter
/// of the size cap. Retention: files older than RetentionDays are deleted, then the oldest files until the folder is
/// under MaxTotalBytes. A full queue drops events (a <c>log_dropped</c> line reports how many) rather than slowing a
/// request.
/// </summary>
public sealed class EventLogWriter : IEventSink, IDisposable
{
    private readonly EventLogOptions _opt;
    private readonly Func<DateTimeOffset> _now;
    private readonly Channel<EventRecord> _queue;   // serialized on the writer thread, not the request thread
    private readonly Task _pump;
    private long _dropped, _droppedReported, _written, _bytes, _accepted, _processed;
    private StreamWriter? _file;
    private string? _fileDate;
    private int _part;
    private long _fileBytes;
    private long _sinceCleanup;
    private volatile bool _disposed;

    public EventLogWriter(EventLogOptions options, Func<DateTimeOffset>? now = null)
    {
        _opt = options;
        _now = now ?? (() => DateTimeOffset.Now);
        System.IO.Directory.CreateDirectory(_opt.Directory);
        LoadOrCreateSalt();
        _queue = Channel.CreateBounded<EventRecord>(new BoundedChannelOptions(Math.Max(100, _opt.QueueCapacity))
        {
            SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait,   // only TryWrite is used: false when full (DropWrite would hide drops)
        });
        Cleanup();
        _pump = Task.Run(PumpAsync);
    }

    public bool Enabled => !_disposed;
    public long Written => Interlocked.Read(ref _written);
    public long Dropped => Interlocked.Read(ref _dropped);
    /// <summary>Events taken into the queue (each one is written unless the disk fails).</summary>
    public long Accepted => Interlocked.Read(ref _accepted);
    public long BytesWritten => Interlocked.Read(ref _bytes);
    public string Directory => _opt.Directory;

    public void Emit(EventRecord e)
    {
        if (_disposed) return;
        // the caller only stamps the time and enqueues; masking + JSON happen on the writer thread
        e.At ??= _now();
        if (_queue.Writer.TryWrite(e)) Interlocked.Increment(ref _accepted);
        else Interlocked.Increment(ref _dropped);
    }

    /// <summary>Waits until everything queued so far is on disk (tests, shutdown).</summary>
    public async Task FlushAsync(TimeSpan? timeout = null)
    {
        var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (Interlocked.Read(ref _processed) < Interlocked.Read(ref _accepted) && DateTime.UtcNow < until) await Task.Delay(5);
        lock (_fileGate) { ReportDrops(); _file?.Flush(); }
    }

    private readonly object _fileGate = new();

    private async Task PumpAsync()
    {
        var reader = _queue.Reader;
        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                lock (_fileGate)
                {
                    while (reader.TryRead(out var e))
                    {
                        string? line = null;
                        try { line = EventJson.Serialize(e, e.At ?? _now()); }
                        catch (Exception) { Interlocked.Increment(ref _dropped); }
                        if (line != null) WriteLine(line);
                        Interlocked.Increment(ref _processed);
                    }
                    ReportDrops();
                    _file?.Flush();
                }
            }
        }
        catch (Exception) { /* logging must never take the server down */ }
        finally
        {
            lock (_fileGate) { _file?.Flush(); _file?.Dispose(); _file = null; }
        }
    }

    private void ReportDrops()
    {
        var d = Interlocked.Read(ref _dropped);
        if (d == _droppedReported) return;
        var e = new EventRecord("log", EventNames.LogDropped).With("count", d - _droppedReported).With("total", d);
        _droppedReported = d;
        WriteLine(EventJson.Serialize(e, _now()));
    }

    private void WriteLine(string line)
    {
        try
        {
            var now = _now();
            var date = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            var partCap = Math.Max(64 * 1024, _opt.MaxTotalBytes / 4);
            if (_file == null || date != _fileDate || _fileBytes >= partCap)
                Open(date, rollPart: _file != null && date == _fileDate);
            var n = Encoding.UTF8.GetByteCount(line) + 1;
            _file!.Write(line);
            _file.Write('\n');
            _fileBytes += n;
            _sinceCleanup += n;
            Interlocked.Add(ref _bytes, n);
            Interlocked.Increment(ref _written);
            if (_sinceCleanup > Math.Max(1024 * 1024, _opt.MaxTotalBytes / 20))
            {
                _sinceCleanup = 0;
                Cleanup();
            }
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _dropped);
        }
    }

    private void Open(string date, bool rollPart)
    {
        _file?.Flush();
        _file?.Dispose();
        _part = rollPart ? _part + 1 : 1;
        string path;
        while (true)
        {
            path = PathFor(date, _part);
            if (rollPart || !File.Exists(path) || new FileInfo(path).Length < Math.Max(64 * 1024, _opt.MaxTotalBytes / 4)) break;
            _part++;
        }
        var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
        _file = new StreamWriter(fs, new UTF8Encoding(false), 64 * 1024) { AutoFlush = false };
        _fileDate = date;
        _fileBytes = fs.Length;
        Cleanup();
    }

    private string PathFor(string date, int part) =>
        Path.Combine(_opt.Directory, part <= 1 ? $"events-{date}.jsonl" : $"events-{date}-{part:000}.jsonl");

    /// <summary>Deletes files past retention, then the oldest until the folder is under the size cap.</summary>
    public void Cleanup()
    {
        try
        {
            var files = new DirectoryInfo(_opt.Directory).GetFiles("events-*.jsonl")
                .OrderBy(f => f.Name, StringComparer.Ordinal).ToList();
            var current = _file?.BaseStream is FileStream fs ? fs.Name : null;
            var cutoff = _now().Date.AddDays(-Math.Max(1, _opt.RetentionDays) + 1);
            foreach (var f in files.ToList())
            {
                if (DateOf(f.Name) is DateTime d && d < cutoff && !SamePath(f.FullName, current))
                {
                    TryDelete(f);
                    files.Remove(f);
                }
            }
            long total = files.Sum(f => f.Length);
            foreach (var f in files.ToList())
            {
                if (total <= _opt.MaxTotalBytes) break;
                if (SamePath(f.FullName, current)) continue;
                total -= f.Length;
                TryDelete(f);
            }
        }
        catch (Exception) { }
    }

    private static bool SamePath(string a, string? b) => b != null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private static void TryDelete(FileInfo f)
    {
        try { f.Delete(); } catch (Exception) { }
    }

    public static DateTime? DateOf(string fileName)
    {
        // events-20261117.jsonl / events-20261117-002.jsonl
        if (fileName.Length < 15 || !fileName.StartsWith("events-", StringComparison.Ordinal)) return null;
        return DateTime.TryParseExact(fileName.Substring(7, 8), "yyyyMMdd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var d) ? d : null;
    }

    private void LoadOrCreateSalt()
    {
        try
        {
            var path = Path.Combine(_opt.Directory, ".salt");
            byte[] salt;
            if (File.Exists(path) && (salt = File.ReadAllBytes(path)).Length >= 16)
            {
                EventIds.SetIpSalt(salt);
                return;
            }
            salt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            File.WriteAllBytes(path, salt);
            EventIds.SetIpSalt(salt);
        }
        catch (Exception) { /* keep the per-process random salt */ }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queue.Writer.TryComplete();
        try { _pump.Wait(TimeSpan.FromSeconds(5)); } catch (Exception) { }
    }
}
