namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-05 hook lock] With <see cref="HookLockEnabled"/>, units are only put together when every human in them reported the same
/// lock key: the hook DLL by default, or hook + bngrw.dll + lmgrw.dll when <see cref="HookLockIncludeGameDlls"/> is on. A human with
/// no key counts as the "unknown" key, so players on older Clients (or with no fresh presence) meet each other only. Hard rule, never
/// relaxed by waiting, and it only removes pairings, so the other rules (four humans for Mix Match, no CPU fill for paired teams, no
/// cross-world team rooms unless switched on) are untouched. Federated units carry their home server's keys; a ticket from a peer that
/// sends none counts as unknown. Off by default: nothing changes. bngrw and lmgrw hashes are still stored and written (8-character
/// prefixes) when a match is disputed, even when they are not part of the lock key.
/// </summary>
public sealed partial class Matchmaker
{
    /// <summary>HookLock.Enabled.</summary>
    public bool HookLockEnabled { get; set; }

    /// <summary>HookLock.IncludeGameDlls: the lock key also includes bngrw.dll and lmgrw.dll.</summary>
    public bool HookLockIncludeGameDlls { get; set; }

    /// <summary>The hook key a wire pilot id reported in presence (<see cref="HookLock.Unknown"/> when none or stale). Called under the queue lock.</summary>
    public Func<uint, string>? HookKeyOf { get; set; }

    /// <summary>Hook, bngrw.dll and lmgrw.dll for a wire pilot id. When set, this is preferred over <see cref="HookKeyOf"/>.</summary>
    public Func<uint, DllSet>? HookDllsOf { get; set; }

    /// <summary>Pairs kept apart by the hook lock (diagnostics / tests).</summary>
    public int HookLockBlocks { get; private set; }

    private readonly HashSet<(uint, uint)> _hookLockLogged = new();

    DllSet LookupLocal(uint am)
    {
        if (am == 0) return DllSet.Empty;
        try
        {
            if (HookDllsOf is { } f) return f(am);
            if (HookKeyOf is { } k) return new DllSet(HookLock.Normalize(k(am)), "", "");
        }
        catch (Exception) { }
        return DllSet.Empty;
    }

    DllSet RemoteSet(RemoteTicket t, int idx)
    {
        string At(string[]? a) => a is not null && idx < a.Length ? HookLock.Normalize(a[idx]) : HookLock.Unknown;
        return new(At(t.HookKeys), At(t.CardDllKeys), At(t.LmDllKeys));
    }

    /// <summary>One lock key per human of the unit (CPU stand-ins have none). Remote units use the keys their home sent.</summary>
    internal List<string> UnitHookKeys(Unit u) => UnitDlls(u).Select(d => d.ForLock(HookLockIncludeGameDlls)).ToList();

    internal List<DllSet> UnitDlls(Unit u)
    {
        var list = new List<DllSet>();
        var i = 0;
        foreach (var (c, p) in u.Clients.Zip(u.Players))
        {
            var idx = i++;
            if (!Unit.IsHuman(c)) continue;
            list.Add(u.Remote != null ? RemoteSet(u.Remote, idx) : ResolvedDlls(u, p.BanapassportAmId));
        }
        return list;
    }

    /// <summary>Keys for the federation export (one per client of the unit, "" for CPU stand-ins and unknown).</summary>
    internal string[] ExportHookKeys(Unit u) => ExportDlls(u).Select(d => d.Hook).ToArray();
    internal string[] ExportCardDllKeys(Unit u) => ExportDlls(u).Select(d => d.CardDll).ToArray();
    internal string[] ExportLmDllKeys(Unit u) => ExportDlls(u).Select(d => d.LmDll).ToArray();

    internal DllSet[] ExportDlls(Unit u)
    {
        var list = new List<DllSet>();
        foreach (var (c, p) in u.Clients.Zip(u.Players))
        {
            if (!Unit.IsHuman(c) || p.BanapassportAmId == 0) { list.Add(DllSet.Empty); continue; }
            list.Add(ResolvedDlls(u, p.BanapassportAmId));
        }
        return list.ToArray();
    }

    /// <summary>[2026-12-13] Netcode settings fingerprint per client of the unit for the federation export ("" for CPU stand-ins and unknown).
    /// Null when this server has no presence lookup. The raw value is sent; the receiving server applies its own comparison rules.</summary>
    internal string[]? ExportNetcodeProfiles(Unit u)
    {
        if (NetcodeProfileOf is not { } look) return null;
        return u.Clients.Zip(u.Players).Select(x =>
        {
            if (!Unit.IsHuman(x.First) || x.Second.BanapassportAmId == 0) return "";
            try { return NetcodeFingerprint.Clean(ResolvedNetcodeProfile(u, x.Second.BanapassportAmId)) ?? ""; } catch (Exception) { return ""; }
        }).ToArray();
    }

    /// <summary>[2026-12-13] Client version per client of the unit for the federation export ("" for CPU stand-ins and unknown).</summary>
    internal string[]? ExportClientVersions(Unit u)
    {
        if (NetcodeStatusOf is not { } look) return null;
        return u.Clients.Zip(u.Players).Select(x =>
        {
            if (!Unit.IsHuman(x.First) || x.Second.BanapassportAmId == 0) return "";
            try { return BuildInfo.CleanVersion(ResolvedNetcodeStatus(u, x.Second.BanapassportAmId)?.ClientVersion) ?? ""; } catch (Exception) { return ""; }
        }).ToArray();
    }

    /// <summary>True when the lock is off, or every human in both units has the same key.</summary>
    private bool HookLockAllowed(Unit a, Unit b)
    {
        if (!HookLockEnabled) return true;
        var ka = UnitHookKeys(a);
        var kb = UnitHookKeys(b);
        var all = ka.Concat(kb).Distinct(StringComparer.Ordinal).ToList();
        if (all.Count <= 1) return true;
        HookLockBlocks++;
        var key = (Math.Min(a.LeaderNode, b.LeaderNode), Math.Max(a.LeaderNode, b.LeaderNode));
        if (_hookLockLogged.Count > 4096) _hookLockLogged.Clear();
        if (_hookLockLogged.Add(key))
            Log?.Invoke($"hook-lock: node={a.LeaderNode} ({What} {Describe(ka)}) and node={b.LeaderNode} ({What} {Describe(kb)}) kept apart (different {(HookLockIncludeGameDlls ? "hook or game file builds" : "hook builds")})");
        return false;
    }

    private string What => HookLockIncludeGameDlls ? "hook/bngrw/lmgrw" : "hook";

    private static string Describe(List<string> keys) =>
        keys.Count == 0 ? "none" : string.Join("/", keys.Distinct(StringComparer.Ordinal).Select(HookLock.Short));

    /// <summary>Every pair of units passes <see cref="HookLockAllowed"/> (rooms built from three or four units).</summary>
    private bool AllHookLockAllowed(IReadOnlyList<Unit> units)
    {
        for (var i = 0; i < units.Count; i++)
            for (var j = i + 1; j < units.Count; j++)
                if (!HookLockAllowed(units[i], units[j])) return false;
        return true;
    }
}
