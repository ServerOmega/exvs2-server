using System.Diagnostics;

namespace ServerInfinite.GameFolders;

/// <summary>[exvs2-lobbies 2026-11-19] Is the game running from this cab's folder? Files are only written while it
/// isn't (the game reads and rewrites them while running).</summary>
public interface ICabProcessCheck
{
    /// <summary>Why the cab counts as running, or null when it's closed.</summary>
    string? Running(string gameRoot);
}

public sealed class CabProcessCheck : ICabProcessCheck
{
    public string? Running(string gameRoot)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameRoot));
        if (OperatingSystem.IsWindows())
        {
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    string name;
                    try { name = p.ProcessName; } catch { continue; }
                    if (!name.StartsWith("vsac", StringComparison.OrdinalIgnoreCase)) continue;
                    string? exe = null;
                    try { exe = p.MainModule?.FileName; } catch { }
                    var why = Classify(exe ?? name + ".exe", root, name);
                    if (why is not null) return why;
                }
            }
            return null;
        }
        try
        {
            foreach (var d in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(d), out _)) continue;
                string cmd;
                try { cmd = File.ReadAllText(Path.Combine(d, "cmdline")).Replace('\0', '\n'); } catch { continue; }
                if (!cmd.Contains("vsac", StringComparison.OrdinalIgnoreCase)) continue;
                var why = Classify(cmd, root, "vsac");
                if (why is not null) return why;
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// One game process against a cab folder: its exe path (Windows) or its command line with one argument per line
    /// (Linux / Wine). Running when the vsac exe is in that folder (also through Wine's Z:\ paths) or when its folder
    /// can't be told (a bare "vsac29_Release.exe": the safe answer is "running"). Not running when it's clearly another
    /// folder, including a sibling like EXVS2IB_V29_P2 next to EXVS2IB_V29.
    /// </summary>
    public static string? Classify(string exeOrArgs, string root, string name)
    {
        var r = root.Replace('\\', '/').TrimEnd('/');
        var candidates = new List<string> { r };
        if (r.StartsWith('/')) candidates.Add("Z:" + r);
        var args = exeOrArgs.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(a => a.Contains("vsac", StringComparison.OrdinalIgnoreCase)).ToList();
        if (args.Count == 0) return null;
        foreach (var raw in args)
        {
            var a = raw.Replace('\\', '/');
            if (!a.Contains('/')) return $"the game ({name}) is running and its folder can't be checked";
            foreach (var c in candidates)
                if (a.Contains(c + "/", StringComparison.OrdinalIgnoreCase))
                    return $"the game ({name}) is running from this cab's folder";
        }
        return null;
    }
}
