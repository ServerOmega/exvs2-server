namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-05 hook lock] The hook, card-reader (bngrw.dll) and LM library (lmgrw.dll) hashes a Client reported for one
/// cab. Empty strings are unknown (not reported or not a 64-hex SHA-256).
/// </summary>
public readonly record struct DllSet(string Hook, string CardDll, string LmDll)
{
    public static readonly DllSet Empty = new("", "", "");

    /// <summary>The lock key: just the hook, or hook/bngrw/lmgrw when game DLLs are included ("-" for a missing slot).
    /// All three empty is <see cref="HookLock.Unknown"/>.</summary>
    public string ForLock(bool includeGameDlls)
    {
        if (!includeGameDlls) return Hook;
        if (Hook.Length == 0 && CardDll.Length == 0 && LmDll.Length == 0) return HookLock.Unknown;
        return Slot(Hook) + "/" + Slot(CardDll) + "/" + Slot(LmDll);
    }

    static string Slot(string s) => s.Length == 0 ? "-" : s;

    /// <summary>Log label for one seat: 8-character prefixes only, never a path or a player id.</summary>
    public string Seat() => $"hook={HookLock.Short(Hook)} bngrw={HookLock.Short(CardDll)} lmgrw={HookLock.Short(LmDll)}";
}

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

    public static DllSet SetOf(string? hookKey, string? hookSha256, string? cardDllKey, string? lmDllKey) =>
        new(KeyOf(hookKey, hookSha256), Normalize(cardDllKey), Normalize(lmDllKey));

    /// <summary>Short label for logs: the first 8 hex digits of each hash ("unknown" when empty). Never the full value.</summary>
    public static string Short(string key)
    {
        if (key.Length == 0) return "unknown";
        // a composite lock key (hook/bngrw/lmgrw) keeps each slot's prefix
        if (key.Contains('/')) return string.Join("/", key.Split('/').Select(Part));
        return string.Join("+", key.Split('+').Select(Part));
    }

    static string Part(string h) => h == "-" || h.Length == 0 ? "unknown" : h.Length > 8 ? h[..8] : h;

    /// <summary>The wire pilot id in a match gid (<c>home/amId</c>), or null when it isn't a number.</summary>
    public static uint? PilotOfGid(string gid)
    {
        var am = gid.LastIndexOf('/') is var i and >= 0 && i < gid.Length - 1 ? gid[(i + 1)..] : gid;
        return uint.TryParse(am, out var id) && id != 0 ? id : null;
    }

    /// <summary>One log line for a disputed or failed match: 8-character prefixes only, no player ids, paths or full hashes.</summary>
    public static string DisputeLine(uint roomId, string verdict, IEnumerable<string> reasons, IEnumerable<DllSet> seats)
    {
        var why = reasons.Any() ? " (" + string.Join(",", reasons) + ")" : "";
        var body = string.Join("; ", seats.Select(s => s.Seat()));
        if (body.Length == 0) body = "none";
        return $"hook-dlls: room={roomId} {verdict}{why} seats: {body}";
    }
}
