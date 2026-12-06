namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-05 hook lock] With <see cref="HookLockEnabled"/>, units are only put together when every human in them reported the same
/// hook key (<see cref="HookLock"/>): cabs running different hook DLL builds never share a room in any mode. A human with no key counts
/// as the "unknown" key, so players on older Clients (or with no fresh presence) meet each other only. Hard rule, never relaxed by
/// waiting, and it only removes pairings, so the other rules (four humans for Mix Match, no CPU fill for paired teams, no cross-world
/// team rooms unless switched on) are untouched. Federated units carry their home server's keys; a ticket from a peer that sends none
/// counts as unknown. Off by default: nothing changes.
/// </summary>
public sealed partial class Matchmaker
{
    /// <summary>HookLock.Enabled.</summary>
    public bool HookLockEnabled { get; set; }

    /// <summary>The hook key a wire pilot id reported in presence (<see cref="HookLock.Unknown"/> when none or stale). Called under the queue lock.</summary>
    public Func<uint, string>? HookKeyOf { get; set; }

    /// <summary>Pairs kept apart by the hook lock (diagnostics / tests).</summary>
    public int HookLockBlocks { get; private set; }

    private readonly HashSet<(uint, uint)> _hookLockLogged = new();

    /// <summary>One key per human of the unit (CPU stand-ins have none). Remote units use the keys their home sent.</summary>
    internal List<string> UnitHookKeys(Unit u)
    {
        var list = new List<string>();
        var i = 0;
        foreach (var (c, p) in u.Clients.Zip(u.Players))
        {
            var idx = i++;
            if (!Unit.IsHuman(c)) continue;
            if (u.Remote != null)
            {
                var keys = u.Remote.HookKeys;
                list.Add(keys is not null && idx < keys.Length ? HookLock.Normalize(keys[idx]) : HookLock.Unknown);
                continue;
            }
            string k;
            try { k = p.BanapassportAmId == 0 || HookKeyOf is null ? HookLock.Unknown : HookLock.Normalize(HookKeyOf(p.BanapassportAmId)); }
            catch (Exception) { k = HookLock.Unknown; }
            list.Add(k);
        }
        return list;
    }

    /// <summary>Keys for the federation export (one per client of the unit, "" for CPU stand-ins and unknown).</summary>
    internal string[] ExportHookKeys(Unit u)
    {
        var list = new List<string>();
        foreach (var (c, p) in u.Clients.Zip(u.Players))
        {
            if (!Unit.IsHuman(c) || p.BanapassportAmId == 0 || HookKeyOf is null) { list.Add(HookLock.Unknown); continue; }
            try { list.Add(HookLock.Normalize(HookKeyOf(p.BanapassportAmId))); } catch (Exception) { list.Add(HookLock.Unknown); }
        }
        return list.ToArray();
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
            Log?.Invoke($"hook-lock: node={a.LeaderNode} (hook {Describe(ka)}) and node={b.LeaderNode} (hook {Describe(kb)}) kept apart (different hook builds)");
        return false;
    }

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
