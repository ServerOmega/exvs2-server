namespace ServerInfinite.GameFolders;

/// <summary>[exvs2-lobbies 2026-11-19] Backups next to each edited file: name.bak-web-yyyyMMdd-HHmmss-fff (one stamp per
/// save, so Undo restores the whole save), name.bak-preundo-... (the state Undo replaced), name.bak-undone-... (a save
/// already undone). The newest 20 of each kind are kept per file.</summary>
public static class GameFolderBackups
{
    public const string Web = ".bak-web-", PreUndo = ".bak-preundo-", Undone = ".bak-undone-";
    public const int Keep = 20;

    public static string Stamp(DateTime now) => now.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture);

    public static string PathFor(string file, string kind, string stamp) => file + kind + stamp;

    /// <summary>Stamps of a file's backups of one kind, newest first.</summary>
    public static List<string> Stamps(string file, string kind)
    {
        var dir = Path.GetDirectoryName(file)!;
        var prefix = Path.GetFileName(file) + kind;
        if (!Directory.Exists(dir)) return new();
        return Directory.EnumerateFiles(dir, prefix + "*").Select(Path.GetFileName).Where(n => n is not null && n.Length > prefix.Length)
            .Select(n => n![prefix.Length..]).Where(s => s.Length >= 19 && !s.EndsWith(".tmp", StringComparison.Ordinal))
            .OrderByDescending(s => s, StringComparer.Ordinal).ToList();
    }

    public static void Prune(string file)
    {
        foreach (var kind in new[] { Web, PreUndo, Undone })
            foreach (var old in Stamps(file, kind).Skip(Keep))
                try { File.Delete(PathFor(file, kind, old)); } catch { }
    }

    public static DateTime? ParseStamp(string stamp) =>
        DateTime.TryParseExact(stamp.Length >= 19 ? stamp[..19] : stamp, "yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var t) ? t : null;
}
