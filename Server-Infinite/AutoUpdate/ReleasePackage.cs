using System.Formats.Tar;
using System.IO.Compression;

namespace ServerInfinite.AutoUpdate;

/// <summary>
/// [2026-12-13 auto-update] Checks and unpacks a downloaded server release, and knows which install files are never
/// program files (configuration and data). The same list as tools/vps/deploy.sh keeps: the updater never writes,
/// moves or deletes any of them.
/// </summary>
public static class ReleasePackage
{
    /// <summary>Top-level names (exact, or a prefix when ending in '*') that belong to the operator, not the build.</summary>
    public static readonly string[] ProtectedNames =
    {
        "Configurations", "appsettings.json", "appsettings.Development.json", "Data", "Logs", "backups",
        "ServerInfinite.db*", "mms_nodeids.json", "tag_invites.json*", "tag_keys.json*", "friends.json*", "friends_outbox.json*",
        "leaderboard*", "tag_server_id.txt", "master_server*", "custom_rooms.json*", "lm_pair_secret.txt*", "redecide-*",
        "identity*", "*.pem", "*.key", "*.pfx", "*.db", "*.db-shm", "*.db-wal", "*.bak-*", "BUILD_VERSION.installed",
    };

    /// <summary>True when the first segment of <paramref name="relPath"/> is configuration or data.</summary>
    public static bool IsProtected(string relPath)
    {
        var first = relPath.Replace('\\', '/').TrimStart('/').Split('/')[0];
        if (first.Length == 0) return true;
        foreach (var p in ProtectedNames)
        {
            if (p.StartsWith('*') && p.EndsWith('*') && p.Length > 2) { if (first.Contains(p[1..^1], StringComparison.OrdinalIgnoreCase)) return true; }
            else if (p.StartsWith('*')) { if (first.EndsWith(p[1..], StringComparison.OrdinalIgnoreCase)) return true; }
            else if (p.EndsWith('*')) { if (first.StartsWith(p[..^1], StringComparison.OrdinalIgnoreCase)) return true; }
            else if (first.Equals(p, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// Signature first, then hash: SHA256SUMS.sig must be a valid signature of the exact SHA256SUMS bytes by a trusted key,
    /// and the archive's SHA-256 must match its SHA256SUMS line. Returns null when good, else why not.
    /// </summary>
    public static string? Verify(string dir, string archiveName, IEnumerable<string>? keys = null)
    {
        var sumsPath = Path.Combine(dir, ReleaseSignature.SumsName);
        var sigPath = Path.Combine(dir, ReleaseSignature.SigName);
        var archive = Path.Combine(dir, archiveName);
        if (!File.Exists(sumsPath) || !File.Exists(sigPath) || !File.Exists(archive)) return "the release is missing SHA256SUMS, SHA256SUMS.sig or " + archiveName;
        var trusted = (keys ?? ReleaseSignature.TrustedKeys).ToArray();
        if (trusted.Length == 0) return ReleaseSignature.NoKeyMessage;
        var sums = File.ReadAllBytes(sumsPath);
        if (sums.Length > 64 * 1024) return "SHA256SUMS is too large";
        if (!ReleaseSignature.Verify(sums, File.ReadAllText(sigPath), trusted))
            return "SHA256SUMS.sig is not a valid signature by a trusted server release key (rejected)";
        var map = ReleaseSignature.ParseSums(sums);
        if (!map.TryGetValue(archiveName, out var want)) return archiveName + " is not listed in SHA256SUMS";
        var got = ReleaseSignature.Sha256Hex(archive);
        if (!string.Equals(want, got, StringComparison.OrdinalIgnoreCase))
            return $"{archiveName} doesn't match its checksum (SHA256SUMS {want[..12]}..., file {got[..12]}...)";
        return null;
    }

    /// <summary>
    /// Unpacks the program files from <c>exvs2-server-&lt;rid&gt;/</c> inside the archive into <paramref name="dest"/>.
    /// Only regular files and folders; links, devices, absolute paths, ".." and anything outside the one top folder make
    /// the whole package fail. Configuration and data names (<see cref="IsProtected"/>) are skipped, never unpacked.
    /// Returns null when good, else why not. <paramref name="skipped"/> lists skipped protected names.
    /// </summary>
    public static string? Extract(string archive, string topFolder, string dest, List<string> skipped, long maxTotalBytes = 1L << 30)
    {
        Directory.CreateDirectory(dest);
        var root = Path.GetFullPath(dest).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        long total = 0; int files = 0;
        using var fs = File.OpenRead(archive);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var tar = new TarReader(gz);
        TarEntry? e;
        while ((e = tar.GetNextEntry()) is not null)
        {
            var name = e.Name.Replace('\\', '/');
            while (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
            name = name.TrimEnd('/');
            if (name.Length == 0 || name == ".") continue;
            if (e.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes) continue;
            if (name.StartsWith('/') || name.Contains(':') || name.Split('/').Any(s => s is ".." or ""))
                return "unsafe path in the archive: " + name;
            var parts = name.Split('/');
            if (parts[0] != topFolder) return $"the archive must hold everything under {topFolder}/ (found {name})";
            if (parts.Length == 1)
            {
                if (e.EntryType != TarEntryType.Directory) return $"{topFolder} must be a folder";
                continue;
            }
            var rel = string.Join('/', parts[1..]);
            if (IsProtected(rel)) { if (!skipped.Contains(parts[1])) skipped.Add(parts[1]); continue; }
            var target = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(root, StringComparison.Ordinal)) return "unsafe path in the archive: " + name;
            switch (e.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(target);
                    break;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                    total += e.Length;
                    if (total > maxTotalBytes) return "the archive unpacks to more than " + (maxTotalBytes >> 20) + " MB";
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    using (var o = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
                        e.DataStream?.CopyTo(o);
                    if (!OperatingSystem.IsWindows())
                    {
                        var exec = ((int)e.Mode & 0x49) != 0; // any x bit
                        File.SetUnixFileMode(target, exec
                            ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute
                            : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                    }
                    files++;
                    break;
                default:
                    return $"the archive holds a link or special file ({name}, {e.EntryType}); refused";
            }
        }
        if (files == 0) return "the archive holds no files";
        return null;
    }

    /// <summary>The unpacked build must hold the Server-Infinite program and a BUILD_VERSION that names
    /// <paramref name="version"/>. Returns null when good, else why not. Also makes the program files executable.</summary>
    public static string? CheckStagedBuild(string staged, ReleaseVersion version)
    {
        var exe = Path.Combine(staged, "Server-Infinite");
        if (!File.Exists(exe)) return "the release has no Server-Infinite program";
        var vf = Path.Combine(staged, "BUILD_VERSION");
        if (!File.Exists(vf)) return "the release has no BUILD_VERSION file";
        var text = File.ReadLines(vf).FirstOrDefault()?.Trim() ?? "";
        if (!ReleaseVersion.TryParse(text, out var bv) || bv.CompareTo(version) != 0)
            return $"the release's BUILD_VERSION ({text}) doesn't match its tag ({version})";
        if (!OperatingSystem.IsWindows())
            foreach (var x in new[] { "Server-Infinite", "createdump" })
            {
                var p = Path.Combine(staged, x);
                if (File.Exists(p)) File.SetUnixFileMode(p, (UnixFileMode)0b111_101_101);
            }
        return null;
    }

    /// <summary>Every file under <paramref name="dir"/>, as '/'-separated paths relative to it.</summary>
    public static List<string> ListFiles(string dir) =>
        Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/')).OrderBy(f => f, StringComparer.Ordinal).ToList()
            : new List<string>();
}
