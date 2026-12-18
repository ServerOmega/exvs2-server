using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using ServerInfinite.Lobbies;

namespace ServerInfinite.Operator;

public sealed record LogFileInfo(string Name, long Bytes, DateTime ModifiedUtc);
public sealed record LogLine(string File, string Text, bool Error);

/// <summary>
/// [2026-12-17 log manager] Reads the server's log files (Logs/log-*.txt and the structured event files) for the live
/// tail, search and the log bundle. Read-only, only when an operator asks, and reads at most the last
/// <see cref="MaxTailBytes"/> of each file, so it never loads whole logs. IP addresses are masked unless the caller has
/// player_ips; card secrets are always masked.
/// </summary>
public sealed partial class LogManager
{
    public const int MaxTailBytes = 2 * 1024 * 1024;
    private readonly string _root;
    private readonly string[] _dirs;

    public LogManager(string contentRoot, string? structuredDir = null)
    {
        _root = contentRoot;
        _dirs = new[] { Path.Combine(contentRoot, "Logs"), Path.GetFullPath(Path.Combine(contentRoot, structuredDir ?? "./Logs/events")) }.Distinct().ToArray();
    }

    public List<LogFileInfo> Files()
    {
        var list = new List<LogFileInfo>();
        foreach (var d in _dirs)
        {
            if (!Directory.Exists(d)) continue;
            foreach (var f in Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
            {
                var ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext is not (".txt" or ".log" or ".jsonl" or ".json")) continue;
                var fi = new FileInfo(f);
                list.Add(new LogFileInfo(Rel(f), fi.Length, fi.LastWriteTimeUtc));
            }
        }
        return list.OrderByDescending(f => f.ModifiedUtc).ToList();
    }

    private string Rel(string full) => Path.GetRelativePath(_root, full).Replace('\\', '/');

    private string? Resolve(string rel)
    {
        if (string.IsNullOrWhiteSpace(rel) || rel.Contains("..")) return null;
        var full = Path.GetFullPath(Path.Combine(_root, rel));
        return _dirs.Any(d => full.StartsWith(Path.GetFullPath(d) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) && File.Exists(full) ? full : null;
    }

    [GeneratedRegex(@"\b(ERR|FTL|Error|Fatal|Exception)\b|\[(ERR|FTL)\]")]
    private static partial Regex ErrorRx();

    /// <summary>The newest lines (optionally of one file), filtered by search text and level.</summary>
    public List<LogLine> Tail(string? file, string? search, bool errorsOnly, int max, bool showIps)
    {
        max = Math.Clamp(max, 10, 2000);
        var files = string.IsNullOrWhiteSpace(file) ? Files().Take(3).Select(f => f.Name).ToList() : new List<string> { file };
        var lines = new List<(DateTime t, LogLine l)>();
        foreach (var rel in files)
        {
            var full = Resolve(rel);
            if (full is null) continue;
            var modified = File.GetLastWriteTimeUtc(full);
            foreach (var raw in ReadTail(full))
            {
                if (errorsOnly && !ErrorRx().IsMatch(raw)) continue;
                if (!string.IsNullOrWhiteSpace(search) && !raw.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                lines.Add((modified, new LogLine(rel, Mask(raw, showIps), ErrorRx().IsMatch(raw))));
            }
        }
        return lines.Select(x => x.l).TakeLast(max).ToList();
    }

    private static IEnumerable<string> ReadTail(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, fs.Length - MaxTailBytes);
            fs.Seek(start, SeekOrigin.Begin);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            if (start > 0) sr.ReadLine(); // partial line
            var all = new List<string>();
            while (sr.ReadLine() is { } line) { all.Add(line); if (all.Count > 20000) all.RemoveAt(0); }
            return all;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }

    public static string Mask(string line, bool showIps)
    {
        var s = LogMask.Mask(line);
        s = LogMask.MaskUrlSecrets(s);
        return showIps ? s : LogMask.MaskNetwork(s);
    }

    /// <summary>Zip of the newest log files (up to <paramref name="days"/> days, 20 files), masked.</summary>
    public byte[] Bundle(int days, bool showIps, out int count)
    {
        days = Math.Clamp(days, 1, 30);
        var cutoff = DateTime.UtcNow.AddDays(-days);
        using var ms = new MemoryStream();
        count = 0;
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            foreach (var f in Files().Where(f => f.ModifiedUtc >= cutoff).Take(20))
            {
                var full = Resolve(f.Name);
                if (full is null) continue;
                var e = zip.CreateEntry(f.Name.Replace('/', '_'));
                using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
                try
                {
                    using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if (fs.Length > 20 * 1024 * 1024) fs.Seek(fs.Length - 20 * 1024 * 1024, SeekOrigin.Begin);
                    using var sr = new StreamReader(fs, Encoding.UTF8);
                    while (sr.ReadLine() is { } line) w.WriteLine(Mask(line, showIps));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { w.WriteLine("(couldn't read this file)"); }
                count++;
            }
        }
        return ms.ToArray();
    }

    /// <summary>Errors in the last <paramref name="minutes"/> minutes, from the newest files.</summary>
    public int RecentErrors(int minutes)
    {
        var cutoff = DateTime.Now.AddMinutes(-minutes);
        var n = 0;
        foreach (var f in Files().Where(f => f.ModifiedUtc >= cutoff.ToUniversalTime()).Take(3))
        {
            var full = Resolve(f.Name);
            if (full is null) continue;
            foreach (var line in ReadTail(full))
            {
                if (!ErrorRx().IsMatch(line)) continue;
                var stamp = line.Length >= 19 && DateTime.TryParse(line[..19], out var t) ? t : (DateTime?)null;
                if (stamp is null || stamp >= cutoff) n++;
            }
        }
        return n;
    }

    public List<LogLine> RecentErrorLines(int max, bool showIps) => Tail(null, null, true, Math.Clamp(max, 1, 50), showIps);
}
