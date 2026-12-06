namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-05 hook lock] Turns a Client's reported hook fingerprints into one comparable key. A key is one or more lowercase
/// 64-character SHA-256 values, sorted and joined with "+". Empty = unknown (the Client reported nothing usable).
/// </summary>
public static class HookLock
{
    public const string Unknown = "";
    public const int MaxHashes = 8;

    /// <summary>The key for a presence report: <paramref name="hookKey"/> (the cab's own hook, newer Clients) when it is valid,
    /// else <paramref name="hookSha256"/> (all of an older Client's hooks), else <see cref="Unknown"/>.</summary>
    public static string KeyOf(string? hookKey, string? hookSha256)
    {
        var k = Normalize(hookKey);
        return k.Length > 0 ? k : Normalize(hookSha256);
    }

    /// <summary>Comma, plus or space separated SHA-256 values to a key. Anything that isn't a 64-hex value makes the whole
    /// value unknown (never a partial key that could match something it shouldn't).</summary>
    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 1024) return Unknown;
        var parts = raw.Split(new[] { ',', '+', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts.Length > MaxHashes) return Unknown;
        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var p in parts)
        {
            if (p.Length != 64 || !p.All(Uri.IsHexDigit)) return Unknown;
            set.Add(p.ToLowerInvariant());
        }
        return string.Join("+", set);
    }

    /// <summary>Short label for logs: the first 8 hex digits of each hash ("unknown" when empty). Never the full value.</summary>
    public static string Short(string key) =>
        key.Length == 0 ? "unknown" : string.Join("+", key.Split('+').Select(h => h.Length > 8 ? h[..8] : h));
}
