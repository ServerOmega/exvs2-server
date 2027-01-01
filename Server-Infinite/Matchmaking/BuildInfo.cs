using System.Reflection;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [exvs2-lobbies 2026-11-19] This program's version for GET /status, GET /players, the WebUI and the presence it
/// sends: <see cref="SemVer"/> plus the short git commit ("0.7.0+0f850d1"). The commit comes from the assembly's
/// InformationalVersion (the .NET SDK appends "+&lt;sha&gt;" when built from a git checkout) or, failing that, the
/// BUILD_COMMIT file that tools/vps/deploy.sh writes next to the program. Unknown commit = SemVer alone.
/// </summary>
public static class BuildInfo
{
    /// <summary>The matchmaker / Server-Infinite release line. Bump on each tagged release.</summary>
    public const string SemVer = "0.7.10";

    /// <summary>Product tag this program puts in front of its version in presence reports.</summary>
    public const string Product = "server-infinite";

    /// <summary>Game version sent when nothing better is known: Infinite Boost 1.13, build 106547. That is what the test
    /// menu's system info shows on the operator's cabs ("GIB113-1-ST-MPRO-A30 (Build:106547)", 2026-11-19). Written so it
    /// survives <see cref="CleanVersion"/> (no spaces or brackets), so older matchmakers show it unchanged.
    /// TODO(game-version): the game reports m_GameVersion (major/minor/micro) in replay/result data; check whether its
    /// 13.x value maps to "1.13" and report that once read from a real match.</summary>
    public const string DefaultGameVersion = "IB-1.13-b106547";

    public const int MaxVersionLength = 48;

    private static readonly Lazy<string> CommitLazy = new(() => ReadCommit(
        typeof(BuildInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
        AppContext.BaseDirectory));

    /// <summary>Short (7) git commit, or "" when unknown.</summary>
    public static string Commit => CommitLazy.Value;

    /// <summary>"0.7.0+0f850d1" (or "0.7.0").</summary>
    public static string Version => Commit.Length > 0 ? SemVer + "+" + Commit : SemVer;

    /// <summary>What this program reports as its client version in presence: "server-infinite/0.7.0+0f850d1".</summary>
    public static string ClientVersion => Product + "/" + Version;

    /// <summary>Commit from "x.y.z+&lt;sha&gt;", else from &lt;baseDir&gt;/BUILD_COMMIT, else "".</summary>
    public static string ReadCommit(string? info, string? baseDir)
    {
        var fromInfo = ShortCommit(info is not null && info.IndexOf('+') is var p and >= 0 ? info[(p + 1)..] : null);
        if (fromInfo.Length > 0) return fromInfo;
        try
        {
            var f = string.IsNullOrEmpty(baseDir) ? null : Path.Combine(baseDir, "BUILD_COMMIT");
            if (f is not null && File.Exists(f)) return ShortCommit(File.ReadLines(f).FirstOrDefault());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return "";
    }

    /// <summary>First 7 hex digits of a commit id, lower case; "" if it isn't one.</summary>
    public static string ShortCommit(string? s)
    {
        s = (s ?? "").Trim().ToLowerInvariant();
        if (s.Length < 7 || s.Length > 64 || !s.All(Uri.IsHexDigit)) return "";
        return s[..7];
    }

    /// <summary>
    /// A client-supplied version string made safe for the public list: letters, digits and . + - _ / only, at most
    /// <see cref="MaxVersionLength"/> characters. Null when nothing usable is left (shown as "unknown").
    /// </summary>
    public static string? CleanVersion(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        var t = new string(v.Trim().Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '+' or '-' or '_' or '/').ToArray());
        if (t.Length == 0) return null;
        return t.Length > MaxVersionLength ? t[..MaxVersionLength] : t;
    }
}
