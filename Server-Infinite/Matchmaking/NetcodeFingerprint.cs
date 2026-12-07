namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-06] Netcode settings fingerprint a Client reports for the cab a card is in ("n1-" + 16 lower-case hex digits:
/// the start of a SHA-256 over that cab's delay settings). Two cabs only agree on input delay, start delay, frame
/// pacing and time sync when these match, so the matchmaker never puts two different non-empty values in one match.
/// A player without a value (older Clients) is compatible with everyone. Anything that isn't exactly the format counts
/// as missing. The value says nothing about the player beyond which delay settings their cab runs.
/// [2026-12-07 ExactMath] The ExactMath switch (added to the fingerprint by Client 0.1.0-pre.7) is ignored when comparing
/// (<see cref="IgnoringExactMath"/>), so cabs with it on, off, or on Clients that don't report it can all be matched.
/// </summary>
public static class NetcodeFingerprint
{
    /// <summary>Header the Client puts on signed matchmaker requests when all its cabs agree.</summary>
    public const string Header = "X-Exvs2-Netcode-Profile";
    public const string Prefix = "n1-";
    public const int HexDigits = 16;

    /// <summary>The value when it is exactly <see cref="Prefix"/> + 16 lower-case hex digits, else null (missing).</summary>
    public static string? Clean(string? v)
    {
        if (v is null || v.Length != Prefix.Length + HexDigits || !v.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        for (var i = Prefix.Length; i < v.Length; i++)
            if (v[i] is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return null;
        return v;
    }

    /// <summary>[2026-12-07 ExactMath] Client 0.1.0-pre.6's shared netcode profile. Its keys and values are exactly pre.7's minus the
    /// ExactMath line, so it is the pre.7 profile with ExactMath taken out.</summary>
    public const string Pre6Shared = "n1-1473871368a619a7";

    /// <summary>[2026-12-07 ExactMath] Client 0.1.0-pre.7's shared netcode profile, ExactMath on (its default).</summary>
    public const string Pre7SharedExactMathOn = "n1-38c764eee5014d1b";

    /// <summary>[2026-12-07 ExactMath] Client 0.1.0-pre.7's shared netcode profile, ExactMath off (also what pre.7 reports for a
    /// cab whose hook predates ExactMath).</summary>
    public const string Pre7SharedExactMathOff = "n1-24ca0601bb399b4e";

    /// <summary>[2026-12-07 pre.5] Client 0.1.0-pre.5's shared netcode profile. Compared with pre.6/pre.7 it differs in three keys:
    /// AgreedStartDelay (0 vs 1), PingProfileHigh.MaxInputDelay (9 vs 10) and PingProfileHigh.SmartDelayMargin (0 vs 1). Pre.5 had no
    /// ExactMath, so it has only this one shared profile.</summary>
    public const string Pre5Shared = "n1-aaf61b1ad1ca268f";

    /// <summary>
    /// [2026-12-07 ExactMath] The value compared for matching: the ExactMath switch is ignored, and Client 0.1.0-pre.5's shared profile
    /// compares as pre.6's (so pre.5 players match everyone). A fingerprint is a hash, so this works on the known values: both pre.7
    /// shared profiles (ExactMath on or off) and the pre.5 shared profile compare as the pre.6 shared profile. Every other value
    /// (and null) is returned unchanged.
    /// </summary>
    public static string? IgnoringExactMath(string? v) => v switch
    {
        Pre7SharedExactMathOn or Pre7SharedExactMathOff or Pre5Shared => Pre6Shared,
        _ => v,
    };

    /// <summary>True when no fingerprint on one side differs from one on the other side (missing values never block).</summary>
    public static bool Allowed(IReadOnlyCollection<string> a, IReadOnlyCollection<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return true;
        foreach (var x in a)
            foreach (var y in b)
                if (!string.Equals(x, y, StringComparison.Ordinal)) return false;
        return true;
    }
}
