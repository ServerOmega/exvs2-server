using ServerInfinite.Matchmaking;

namespace ServerInfinite.Federation;

/// <summary>
/// [2026-12-13 auto-pause] Which peers may cross-match with this server, judged on the version each side signs into its descriptor
/// ("0.7.0+3271299": release line + short git commit, see <see cref="BuildInfo"/>). A peer that is not on the same build is
/// paused (no tickets, offers, rooms) until its descriptor shows the same build again; nothing is switched off by hand.
///
/// Rule (<see cref="Check"/>):
///  - this server's own version can't be read (a test or hand-made build): nothing is ever paused;
///  - the peer reports no usable version (a build older than the descriptor's version field): paused;
///  - different release line ("0.7.0" vs "0.8.0"): paused, whichever is newer;
///  - same release line, both short commits known and different: paused ("not on the same build") unless
///    <c>Federation.RequireSameBuild</c> is off (then the release line alone decides);
///  - same release line and a commit unknown on either side (a build from a source zip, no git, no BUILD_COMMIT file): allowed,
///    because there is nothing to compare.
/// </summary>
public static class FedVersionGate
{
    /// <summary>A version split into its release part ("0.7.0", lower case) and short commit ("" when unknown).</summary>
    public readonly record struct Parts(string Release, string Commit)
    {
        public bool Usable => Release.Length > 0;
        public override string ToString() => Commit.Length > 0 ? Release + "+" + Commit : Release;
    }

    public readonly record struct Verdict(bool Ok, string? Reason);

    /// <summary>"0.7.0+3271299" / "server-infinite/0.7.0+3271299" / "0.7.0" -> parts. No digit-led release = unusable (empty).</summary>
    public static Parts Parse(string? version)
    {
        var v = (version ?? "").Trim().ToLowerInvariant();
        if (v.IndexOf('/') is var slash and >= 0) v = v[(slash + 1)..];
        var plus = v.IndexOf('+');
        var release = plus >= 0 ? v[..plus] : v;
        var commit = plus >= 0 ? BuildInfo.ShortCommit(v[(plus + 1)..]) : "";
        if (release.Length == 0 || !char.IsAsciiDigit(release[0])) return new Parts("", "");
        return new Parts(release, commit);
    }

    /// <summary>-1 / 0 / 1 when both releases start with numeric dotted cores ("0.7.0-beta" -> 0.7.0), else null.</summary>
    private static int? CompareCore(string a, string b)
    {
        static int[]? Core(string s)
        {
            var end = 0;
            while (end < s.Length && (char.IsAsciiDigit(s[end]) || s[end] == '.')) end++;
            var nums = new List<int>();
            foreach (var part in s[..end].Split('.', StringSplitOptions.RemoveEmptyEntries))
                if (int.TryParse(part, out var n)) nums.Add(n); else return null;
            return nums.Count == 0 ? null : nums.ToArray();
        }
        var x = Core(a); var y = Core(b);
        if (x is null || y is null) return null;
        for (var i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            var c = (i < x.Length ? x[i] : 0).CompareTo(i < y.Length ? y[i] : 0);
            if (c != 0) return Math.Sign(c);
        }
        return 0;
    }

    public static Verdict Check(string? local, string? peer, bool requireSameBuild = true)
    {
        var me = Parse(local);
        if (!me.Usable) return new Verdict(true, null);
        var they = Parse(peer);
        if (!they.Usable) return new Verdict(false, $"it reports no usable server version (an older build); this server runs {me}");
        if (!string.Equals(me.Release, they.Release, StringComparison.Ordinal))
        {
            var c = CompareCore(they.Release, me.Release);
            var rel = c is < 0 ? "an older release" : c is > 0 ? "a newer release" : "a different release";
            return new Verdict(false, $"it runs {they} ({rel}); this server runs {me}");
        }
        if (requireSameBuild && me.Commit.Length > 0 && they.Commit.Length > 0 && !string.Equals(me.Commit, they.Commit, StringComparison.Ordinal))
            return new Verdict(false, $"it runs build {they.Commit}; this server runs build {me.Commit} (not the same build)");
        return new Verdict(true, null);
    }
}
