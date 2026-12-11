using nue.protocol.mms;
using ServerInfinite.RelayFallback;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-10 relay support] A cab whose hook has no relay support (an old hook, or a Client that never writes the relay grant)
/// never registers at the room's relay. In a room whose three other seats all registered, that seat is the one that is missing:
/// <list type="bullet">
/// <item>The room is dropped like any no-show (see Matchmaker.NoShowSeat.cs, the relay rule) and the cab gets a strike (the bench).
/// Before, a hook that never used the relay was never judged, and such a room died at the game's own connect timeout (~36 s):
/// on Dec 10 one room was formed six times with the same four cabs, one of them with an old hook.</item>
/// <item>For <see cref="RelayUnsupportedRememberSeconds"/> the cab is not put into a room that needs the relay: a room with a
/// cab of another server (cross-server rooms are where the relay is for) or with a pair the relay would carry from the start
/// (<see cref="RelayHub.PairNeedsRelay"/>). It still plays rooms where everybody reaches everybody directly.</item>
/// <item>Its Client is told: <c>updateNeeded: { reason: "relay_unsupported" }</c> in the presence reply, until the cab's hook
/// registers at a relay, its hook build (the hook key of the hook lock) changes, or the time is up. Nothing about the cab is sent.</item>
/// </list>
/// Other servers learn it through the existing room-abort message (an extra "norelay" field that older servers ignore), so the
/// home server of the cab can tell its Client. Nothing here changes who may be matched with whom for any cab that registered,
/// never fills a seat with a CPU, never holds anybody (the cab keeps searching) and writes nothing to stats.
/// </summary>
public sealed partial class Matchmaker
{
    /// <summary>How long a cab stays "no relay support" after it was seen not to register (s); 0 = off. Off here (tests); config default 900.</summary>
    public double RelayUnsupportedRememberSeconds { get; set; }

    /// <summary>Cab key (local <see cref="StatusKey"/>, or another server's "home|cab") -> when it was seen not to register, and its hook key then.</summary>
    private readonly Dictionary<string, (double At, string Hook)> _relayUnsupported = new();
    /// <summary>Pilot (wire am id) of a local cab that is "no relay support" -> when, its hook key then, its cab key.</summary>
    private readonly Dictionary<uint, (double At, string Hook, string Cab)> _relayUnsupportedAm = new();
    /// <summary>Cabs seen registering at a relay this server hosts.</summary>
    private readonly HashSet<string> _relayCapable = new();
    private const int RelayCapMax = 4096;

    public int RelayUnsupportedCount { get; private set; }

    /// <summary>The key of a seat's cab as the room's host sees it: local cabs by <see cref="StatusKey"/>, another server's by "home|cab".</summary>
    private string? RelayCabKey(RoomTrack tr, Client c)
    {
        if (!tr.Room.IsForeign(c)) return StatusKey(c);
        var k = tr.Remotes.FirstOrDefault(x => ReferenceEquals(x.C, c)).Key;
        return k;
    }

    /// <summary>Under _gate: this cab's hook registered at a relay here, so it speaks the relay (and is not "no relay support" any more).</summary>
    private void NoteRelayRegistered(string key)
    {
        if (_relayCapable.Count >= RelayCapMax) _relayCapable.Clear();
        _relayCapable.Add(key);
        if (_relayUnsupported.Remove(key))
        {
            foreach (var am in _relayUnsupportedAm.Where(kv => kv.Value.Cab == key).Select(kv => kv.Key).ToList()) _relayUnsupportedAm.Remove(am);
            Log?.Invoke("RELAY-SUPPORT a cab that was marked as having no relay support registered at the relay: marked no more");
        }
    }

    /// <summary>Under _gate: the cab never registered while every other seat did.</summary>
    private void MarkRelayUnsupported(Client c, string key, uint am, double now)
    {
        if (RelayUnsupportedRememberSeconds <= 0) return;
        if (_relayUnsupported.Count >= RelayCapMax)
            foreach (var k in _relayUnsupported.OrderBy(kv => kv.Value.At).Take(RelayCapMax / 2).Select(kv => kv.Key).ToList()) _relayUnsupported.Remove(k);
        var hook = am == 0 ? HookLock.Unknown : HookNow(am);
        var fresh = !_relayUnsupported.ContainsKey(key);
        _relayUnsupported[key] = (now, hook);
        if (am != 0) _relayUnsupportedAm[am] = (now, hook, key);
        RelayUnsupportedCount++;
        if (fresh)
            Log?.Invoke($"RELAY-SUPPORT cab={CabOf(c) ?? "-"} node={c.NodeId}: never registered at the relay while the other seats of its room did; kept out of " +
                        $"cross-server rooms and rooms with a relay-first pair for {RelayUnsupportedRememberSeconds:0}s" + (am != 0 ? "; its Client is told to update" : ""));
    }

    private string HookNow(uint am)
    {
        try { return HookKeyOf is { } f ? HookLock.Normalize(f(am)) : HookLock.Unknown; }
        catch (Exception) { return HookLock.Unknown; }
    }

    private bool IsRelayUnsupported(string key, double now)
    {
        if (!_relayUnsupported.TryGetValue(key, out var st)) return false;
        if (now - st.At < RelayUnsupportedRememberSeconds) return true;
        _relayUnsupported.Remove(key);
        return false;
    }

    private static RelayMember RelayMemberOf(Client c) =>
        new(0, c.NodeId, NetDiag.Norm(c.GlobalIpaddress), c.GlobalPort, NetDiag.Norm(c.LocalIpaddress), c.LocalPort,
            c.NatMappingType == NatMappingType.NmAddressAndPortDependent, RelayHub.IsUnreachable(c.GlobalIpaddress, c.GlobalPort));

    private string UnitCabKey(Unit u, Client c) => u.Remote != null ? RemoteCabKey(u.Remote.Home, c) : StatusKey(c);

    /// <summary>Under _gate (from Compatible): may these two units share a room? Not when a cab of one has no relay support and the
    /// room would need the relay between it and a cab of the other. Always true while nobody is marked.</summary>
    private bool RelayCapAllowed(Unit a, Unit b, double now)
    {
        if (RelayUnsupportedRememberSeconds <= 0 || _relayUnsupported.Count == 0) return true;
        return !Blocks(a, b) && !Blocks(b, a);

        bool Blocks(Unit x, Unit y)
        {
            foreach (var cx in x.Clients)
            {
                if (!Unit.IsHuman(cx) || !IsRelayUnsupported(UnitCabKey(x, cx), now)) continue;
                if (IsCrossPair(x, y)) return true;
                var mx = RelayMemberOf(cx);
                if (y.Clients.Any(cy => Unit.IsHuman(cy) && RelayHub.PairNeedsRelay(mx, RelayMemberOf(cy)))) return true;
            }
            return false;
        }
    }

    /// <summary>The card's cab has no relay support and is kept out of rooms that need the relay (the presence reply's updateNeeded).</summary>
    public bool UpdateNeeded(uint pilotId, double now)
    {
        if (pilotId == 0 || RelayUnsupportedRememberSeconds <= 0) return false;
        lock (_gate)
        {
            if (!_relayUnsupportedAm.TryGetValue(pilotId, out var st)) return false;
            // a new hook build (the Client was updated): no longer marked
            var cur = HookNow(pilotId);
            if (st.Hook != HookLock.Unknown && cur != HookLock.Unknown && cur != st.Hook) { Unmark(pilotId, st.Cab); return false; }
            if (now - st.At >= RelayUnsupportedRememberSeconds) { Unmark(pilotId, st.Cab); return false; }
            return true;
        }

        void Unmark(uint am, string cab)
        {
            _relayUnsupportedAm.Remove(am);
            if (!_relayUnsupportedAm.Values.Any(v => v.Cab == cab)) _relayUnsupported.Remove(cab);
        }
    }
}
