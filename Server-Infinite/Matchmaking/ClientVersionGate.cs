namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-13 min client version] Compares the Client version a player reports in presence (<c>exvs2-client/0.1.0-pre.12</c>,
/// possibly with <c>+build</c> metadata) with <c>NetcodeCheck.MinClientVersion</c>. Pure functions, no state.
/// Rules: only <c>exvs2-client</c> versions are judged (another product, such as a card server reporting
/// <c>server-infinite/0.7.0</c>, is never refused); a value that cannot be read never blocks (like a missing netcode fingerprint);
/// <c>+build</c> metadata is ignored; numbers in a pre-release compare as numbers (pre.9 is below pre.12). A pre-release part such as
/// <c>11-test</c> counts as its leading number (11) with a suffix, so a test build of pre.11 stays below pre.12 (plain semver would
/// rank <c>11-test</c> above <c>12</c>, because a text identifier always outranks a number).
/// </summary>
public static class ClientVersionGate
{
    /// <summary>The product tag the Client puts in front of its version.</summary>
    public const string ClientProduct = "exvs2-client";

    /// <summary>A parsed version: major.minor.patch plus pre-release identifiers (empty = a final release).</summary>
    public sealed record Parsed(long Major, long Minor, long Patch, string[] Pre);

    /// <summary>Reads "1.2.3", "v1.2.3-pre.12+abc" or "exvs2-client/1.2.3-pre.12". Null when it isn't a version, or the product
    /// part names something other than the Client (<paramref name="foreignProduct"/> says which).</summary>
    public static Parsed? Parse(string? raw, out bool foreignProduct)
    {
        foreignProduct = false;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var v = raw.Trim();
        var slash = v.IndexOf('/');
        if (slash >= 0)
        {
            var product = v[..slash];
            if (!string.Equals(product, ClientProduct, StringComparison.OrdinalIgnoreCase)) { foreignProduct = true; return null; }
            v = v[(slash + 1)..];
        }
        var plus = v.IndexOf('+');
        if (plus >= 0) v = v[..plus];
        if (v.Length > 1 && (v[0] is 'v' or 'V') && char.IsAsciiDigit(v[1])) v = v[1..];
        string? pre = null;
        var dash = v.IndexOf('-');
        if (dash >= 0) { pre = v[(dash + 1)..]; v = v[..dash]; if (pre.Length == 0) return null; }
        var parts = v.Split('.');
        if (parts.Length != 3) return null;
        if (!TryNum(parts[0], out var major) || !TryNum(parts[1], out var minor) || !TryNum(parts[2], out var patch)) return null;
        var ids = pre is null ? Array.Empty<string>() : pre.Split('.');
        if (ids.Any(i => i.Length == 0 || !i.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))) return null;
        return new Parsed(major, minor, patch, ids);
    }

    public static Parsed? Parse(string? raw) => Parse(raw, out _);

    private static bool TryNum(string s, out long n)
    {
        n = 0;
        return s.Length is > 0 and <= 9 && s.All(char.IsAsciiDigit) && long.TryParse(s, out n);
    }

    /// <summary>Negative when <paramref name="a"/> is older than <paramref name="b"/>, 0 when equal (build metadata ignored), positive when newer.</summary>
    public static int Compare(Parsed a, Parsed b)
    {
        var c = a.Major.CompareTo(b.Major);
        if (c != 0) return c;
        c = a.Minor.CompareTo(b.Minor);
        if (c != 0) return c;
        c = a.Patch.CompareTo(b.Patch);
        if (c != 0) return c;
        if (a.Pre.Length == 0 && b.Pre.Length == 0) return 0;
        if (a.Pre.Length == 0) return 1;       // 0.1.0 is newer than 0.1.0-pre.12
        if (b.Pre.Length == 0) return -1;
        for (var i = 0; i < Math.Min(a.Pre.Length, b.Pre.Length); i++)
        {
            c = CompareId(a.Pre[i], b.Pre[i]);
            if (c != 0) return c;
        }
        return a.Pre.Length.CompareTo(b.Pre.Length);
    }

    private static (bool Numeric, long Num, string Suffix) Split(string id)
    {
        var n = 0;
        while (n < id.Length && char.IsAsciiDigit(id[n])) n++;
        if (n == 0 || n > 9) return (false, 0, id);
        return (true, long.Parse(id[..n]), id[n..]);
    }

    private static int CompareId(string x, string y)
    {
        var (nx, vx, rx) = Split(x);
        var (ny, vy, ry) = Split(y);
        if (nx && ny)
        {
            var c = vx.CompareTo(vy);
            if (c != 0) return c;
            if (rx.Length == 0 && ry.Length == 0) return 0;
            if (rx.Length == 0) return -1;     // 12 is below 12-test
            if (ry.Length == 0) return 1;
            return string.CompareOrdinal(rx, ry);
        }
        if (nx) return -1;                     // a number is below text
        if (ny) return 1;
        return string.CompareOrdinal(x, y);
    }

    /// <summary>True when <paramref name="minimum"/> is empty or a readable version (a bad setting is reported at startup and counts as off).</summary>
    public static bool IsValidMinimum(string? minimum) => string.IsNullOrWhiteSpace(minimum) || Parse(minimum) is not null;

    /// <summary>
    /// True when <paramref name="reported"/> is a Client version below <paramref name="minimum"/>. False when the gate is off, the
    /// minimum can't be read, the reported value is missing or unreadable, or it is another product's version.
    /// </summary>
    public static bool IsBelow(string? reported, string? minimum)
    {
        if (string.IsNullOrWhiteSpace(minimum)) return false;
        var min = Parse(minimum);
        if (min is null) return false;
        var got = Parse(reported, out _);
        return got is not null && Compare(got, min) < 0;
    }
}
