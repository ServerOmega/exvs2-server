namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-06] Netcode settings fingerprint a Client reports for the cab a card is in ("n1-" + 16 lower-case hex digits:
/// the start of a SHA-256 over that cab's delay settings). Two cabs only agree on input delay, start delay, frame
/// pacing and time sync when these match, so the matchmaker never puts two different non-empty values in one match.
/// A player without a value (older Clients) is compatible with everyone. Anything that isn't exactly the format counts
/// as missing. The value says nothing about the player beyond which delay settings their cab runs.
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
