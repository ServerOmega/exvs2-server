using System.Text.RegularExpressions;

namespace ServerInfinite.Common;

/// <summary>[2026-12-13 log retention] What one cleanup run did.</summary>
public sealed record LogCleanupResult(int FilesDeleted, long BytesFreed, int FilesKept, int FoldersSkipped, int Errors);

/// <summary>
/// [2026-12-13 log retention] Deletes old log files, only inside the server's own folders. A folder must resolve to a place
/// strictly inside the server folder and not be one of its protected folders (Data, Configurations, Certificates, wwwroot);
/// only files whose name matches a pattern, does not start with a dot, and whose last write is older than the cutoff are
/// deleted; links are never followed.
/// </summary>
public static class LogRetention
{
    private static readonly string[] Protected = { "Data", "Configurations", "Certificates", "wwwroot" };

    public static LogCleanupResult Run(string root, string directories, string patterns, int retentionDays, DateTime nowUtc)
    {
        if (retentionDays <= 0) return new LogCleanupResult(0, 0, 0, 0, 0);
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var cutoff = nowUtc.AddDays(-retentionDays);
        var regexes = Split(patterns).Where(p => p.IndexOfAny(new[] { '/', '\\' }) < 0)
            .Select(p => new Regex("^" + Regex.Escape(p).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).ToList();
        int deleted = 0, kept = 0, skipped = 0, errors = 0; long freed = 0;
        if (regexes.Count == 0) return new LogCleanupResult(0, 0, 0, Split(directories).Count, 0);
        foreach (var d in Split(directories))
        {
            var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(rootFull, d)));
            if (!IsSafeFolder(rootFull, dir) || !Directory.Exists(dir)) { skipped++; continue; }
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).ToList(); }
            catch (Exception) { errors++; continue; }
            foreach (var f in files)
            {
                var name = Path.GetFileName(f);
                if (name.StartsWith('.') || !regexes.Any(r => r.IsMatch(name))) continue;
                // every file must still resolve inside the folder it was found in (no links out)
                var full = Path.GetFullPath(f);
                if (!full.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.Ordinal)) continue;
                try
                {
                    var fi = new FileInfo(full);
                    if (fi.LinkTarget != null) continue;
                    if (fi.LastWriteTimeUtc >= cutoff) { kept++; continue; }
                    var len = fi.Length;
                    fi.Delete();
                    deleted++; freed += len;
                }
                catch (Exception) { errors++; }
            }
        }
        return new LogCleanupResult(deleted, freed, kept, skipped, errors);
    }

    /// <summary>True when the folder is inside the server folder (not the server folder itself) and not a protected one.</summary>
    public static bool IsSafeFolder(string rootFull, string dirFull)
    {
        var prefix = rootFull + Path.DirectorySeparatorChar;
        if (!dirFull.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var first = dirFull[prefix.Length..].Split(Path.DirectorySeparatorChar, 2)[0];
        if (Protected.Any(p => string.Equals(p, first, StringComparison.OrdinalIgnoreCase))) return false;
        try { if (new DirectoryInfo(dirFull).LinkTarget != null) return false; } catch (Exception) { return false; }
        return true;
    }

    private static List<string> Split(string? s) =>
        (s ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
