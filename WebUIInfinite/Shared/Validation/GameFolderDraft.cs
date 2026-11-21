namespace WebUIInfinite.Shared.Validation;

/// <summary>
/// Setup / Settings "Add a game folder": whether a typed path looks like a folder, and whether
/// Save / Save and continue should be enabled. The server still validates the real folder on add.
/// </summary>
public static class GameFolderDraft
{
    public static bool LooksLikePath(string? path)
    {
        var p = (path ?? "").Trim();
        if (p.Length < 2) return false;
        foreach (var c in p)
        {
            if (c < 32 || c is '<' or '>' or '"' or '|' or '?' or '*') return false;
        }
        // Windows drive: "E:" or "E:\Games\..." / "E:/Games/..."
        if (p.Length >= 2 && char.IsAsciiLetter(p[0]) && p[1] == ':')
            return p.Length == 2 || p[2] is '\\' or '/';
        // UNC \\server\share or //server/share
        if (p.StartsWith(@"\\", StringComparison.Ordinal) || p.StartsWith("//", StringComparison.Ordinal))
            return p.Length >= 5 && p.IndexOfAny(['\\', '/'], 2) >= 0;
        // Rooted Unix
        return p.StartsWith('/') && p.Length >= 2;
    }

    /// <summary>Enable Save / Save and continue when a folder is already listed, or the form has a valid-looking path.</summary>
    public static bool CanSave(int listedCount, string? draftPath) =>
        listedCount > 0 || LooksLikePath(draftPath);

    /// <summary>Same default cab names as picking a folder in the browser (leaf _P2/_P3/_P4, otherwise Main).</summary>
    public static string DefaultCabName(string? path)
    {
        var leaf = Path.GetFileName((path ?? "").Trim().TrimEnd('\\', '/'));
        if (string.IsNullOrEmpty(leaf)) return "Main";
        if (leaf.EndsWith("_P2", StringComparison.OrdinalIgnoreCase)) return "P2";
        if (leaf.EndsWith("_P3", StringComparison.OrdinalIgnoreCase)) return "P3";
        if (leaf.EndsWith("_P4", StringComparison.OrdinalIgnoreCase)) return "P4";
        return "Main";
    }
}
