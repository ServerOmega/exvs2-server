namespace ServerInfinite.GameFolders;

/// <summary>[exvs2-lobbies 2026-11-19] Is this a real EXVS2 Infinite Boost cab folder: vsac29_Release*.exe plus
/// config.ini and/or 29\testmode_pcb.json. Local absolute paths only (no network shares).</summary>
public static class GameFolderCheck
{
    public const string ConfigIni = "config.ini";
    public const string LmIni = "lmnfig.ini";
    public static readonly string PcbJson = Path.Combine("29", "testmode_pcb.json");

    public sealed record Result(bool Ok, string? Path, List<string> Issues, bool HasConfig, bool HasLmnfig, bool HasPcb, bool HasExe);

    /// <summary>The normalized absolute path, or null with why.</summary>
    public static string? Normalize(string? raw, out string? problem)
    {
        problem = null;
        var p = (raw ?? "").Trim().Trim('"');
        if (p.Length == 0) { problem = "Enter the game folder."; return null; }
        if (p.Length > 400) { problem = "That path is too long."; return null; }
        if (p.StartsWith(@"\\", StringComparison.Ordinal) || p.StartsWith("//", StringComparison.Ordinal)) { problem = "Network shares aren't allowed; use a folder on this PC."; return null; }
        if (p.IndexOfAny(System.IO.Path.GetInvalidPathChars()) >= 0 || p.Contains('\0')) { problem = "That path has characters that can't be in a folder name."; return null; }
        if (!System.IO.Path.IsPathFullyQualified(p)) { problem = "Enter the full path, for example E:\\Games\\EXVS2IB_V29."; return null; }
        try { p = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(p)); }
        catch (Exception) { problem = "That path isn't usable."; return null; }
        return p;
    }

    public static Result Check(string? raw)
    {
        var path = Normalize(raw, out var problem);
        if (path is null) return new Result(false, null, new() { problem! }, false, false, false, false);
        if (!Directory.Exists(path)) return new Result(false, path, new() { "That folder doesn't exist on this PC." }, false, false, false, false);
        var issues = new List<string>();
        bool exe;
        try { exe = Directory.EnumerateFiles(path, "vsac29_Release*.exe").Any(); }
        catch (Exception) { exe = false; }
        var cfg = File.Exists(System.IO.Path.Combine(path, ConfigIni));
        var lm = File.Exists(System.IO.Path.Combine(path, LmIni));
        var pcb = File.Exists(System.IO.Path.Combine(path, PcbJson));
        if (!exe) issues.Add("No vsac29_Release.exe here. Pick the folder that has the game's exe.");
        if (!cfg && !pcb) issues.Add("No config.ini or 29\\testmode_pcb.json here.");
        return new Result(issues.Count == 0, path, issues, cfg, lm, pcb, exe);
    }

    /// <summary>A game folder for a quick "looks like a game" hint while browsing.</summary>
    public static bool LooksLikeGame(string dir)
    {
        try { return File.Exists(System.IO.Path.Combine(dir, "vsac29_Release.exe")); }
        catch (Exception) { return false; }
    }
}
