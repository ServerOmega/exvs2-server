namespace ServerInfinite.AutoUpdate;

/// <summary>
/// [2026-12-13 auto-update] Semantic version of a server release (major.minor.patch[-pre]), same rules as the EXVS2
/// Client's AppVersion: a pre-release sorts before its release, numeric pre-release parts compare as numbers, and
/// "+build" metadata (the git commit) is ignored, so "0.7.0+abc1234" equals "0.7.0". Release tags may be written
/// "v0.7.1", "server-v0.7.1" or "0.7.1".
/// </summary>
public sealed record ReleaseVersion(int Major, int Minor, int Patch, string Pre) : IComparable<ReleaseVersion>
{
    public bool IsPrerelease => Pre.Length > 0;

    public static bool TryParse(string? s, out ReleaseVersion v)
    {
        v = new ReleaseVersion(0, 0, 0, "");
        if (string.IsNullOrWhiteSpace(s)) return false;
        s = s.Trim();
        if (s.StartsWith("server-", StringComparison.OrdinalIgnoreCase)) s = s["server-".Length..];
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var plus = s.IndexOf('+'); if (plus >= 0) s = s[..plus];
        var dash = s.IndexOf('-');
        var core = dash >= 0 ? s[..dash] : s;
        var pre = dash >= 0 ? s[(dash + 1)..] : "";
        var parts = core.Split('.');
        if (parts.Length != 3) return false;
        var n = new int[3];
        for (int i = 0; i < 3; i++) if (!int.TryParse(parts[i], System.Globalization.NumberStyles.None, null, out n[i])) return false;
        if (dash >= 0 && (pre.Length == 0 || !pre.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-'))) return false;
        v = new ReleaseVersion(n[0], n[1], n[2], pre);
        return true;
    }

    public static ReleaseVersion Parse(string s) => TryParse(s, out var v) ? v : throw new FormatException("Not a version: " + s);

    public int CompareTo(ReleaseVersion? o)
    {
        if (o is null) return 1;
        int c = Major.CompareTo(o.Major); if (c != 0) return c;
        c = Minor.CompareTo(o.Minor); if (c != 0) return c;
        c = Patch.CompareTo(o.Patch); if (c != 0) return c;
        if (Pre.Length == 0 && o.Pre.Length == 0) return 0;
        if (Pre.Length == 0) return 1;
        if (o.Pre.Length == 0) return -1;
        var a = Pre.Split('.'); var b = o.Pre.Split('.');
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            bool an = int.TryParse(a[i], out var ai), bn = int.TryParse(b[i], out var bi);
            c = an && bn ? ai.CompareTo(bi) : an ? -1 : bn ? 1 : string.CompareOrdinal(a[i], b[i]);
            if (c != 0) return c;
        }
        return a.Length.CompareTo(b.Length);
    }

    public static bool operator >(ReleaseVersion a, ReleaseVersion b) => a.CompareTo(b) > 0;
    public static bool operator <(ReleaseVersion a, ReleaseVersion b) => a.CompareTo(b) < 0;
    public static bool operator >=(ReleaseVersion a, ReleaseVersion b) => a.CompareTo(b) >= 0;
    public static bool operator <=(ReleaseVersion a, ReleaseVersion b) => a.CompareTo(b) <= 0;
    public override string ToString() => $"{Major}.{Minor}.{Patch}" + (Pre.Length > 0 ? "-" + Pre : "");

    /// <summary>This program's release line (<see cref="Matchmaking.BuildInfo.SemVer"/>).</summary>
    public static ReleaseVersion Current => Parse(Matchmaking.BuildInfo.SemVer);
}
