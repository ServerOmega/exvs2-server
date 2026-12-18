using System.Security.Cryptography;
using ServerInfinite.HubPass;
using ServerInfinite.RelayFallback;
using ServerInfinite.Models.Config;

namespace ServerInfinite.PartnerStore;

/// <summary>
/// [2026-12-16 partner store] Two players at different homes play Route Battle (and other in-store partner play)
/// together without being on the same LM. Route Battle picks its partner in the store, never through the online
/// matchmaker, so the pair gets a store of its own on the LM hub (docs/PARTNER-STORE.md).
///
/// Both players ask (POST /tag/partner-store/{pilotId}): for each other by pilot id, or "find a partner" (first come,
/// first served). When both have asked, each gets: the store id, the LM name to join on the hub ("pair-" + store), the
/// seat to use (the first to ask keeps theirs; the other moves if it is the same), and a hook grant for a two-seat
/// session on this server's relay that is signaling only (hole punch and IPv6 coordination; game data is never forwarded
/// here, whatever Relay.ForwardData says). From then on every hub pass this server signs for either card names the
/// store, which is what lets the card in. Nothing is saved: a pair lasts <see cref="PartnerStoreConfigurations.PairMinutes"/>.
/// </summary>
public sealed class PartnerStoreService
{
    public sealed record Ask(uint PilotId, uint Partner, uint CabId, int Seat, string PassId, double At);

    public sealed record Pair(string Store, uint RoomId, uint[] Pilots, uint[] CabIds, int[] Seats, string[] PassIds, double Made, long ExpiresUnix);

    /// <summary>What the Client gets back. State: "waiting" (ask again in RetryMs), "paired", or "error" (Error says why, one line).</summary>
    public sealed record Answer(int Status, string State, string? Error = null, int RetryMs = 0, string? Store = null, string? Lm = null,
        int Seat = 0, uint CabId = 0, uint PartnerPilotId = 0, int PartnerSeat = 0, uint PartnerCabId = 0, string? Grant = null,
        string? HubHost = null, int HubPort = 0, string? HubKeyPin = null, long ExpiresUnix = 0, uint RoomId = 0);

    public const int MaxSeat = 4;
    public const uint FirstRoomId = 0xFE000000u;

    private readonly PartnerStoreConfigurations _cfg;
    private readonly Func<RelayHub?> _hub;
    private readonly Func<double> _now;
    private readonly Func<long> _unix;
    private readonly object _gate = new();
    private readonly Dictionary<uint, Ask> _asks = new();
    private readonly Dictionary<uint, Pair> _pairs = new();
    private readonly Dictionary<string, Pair> _byPass = new(StringComparer.Ordinal);
    private uint _nextRoom = FirstRoomId;

    public PartnerStoreService(PartnerStoreConfigurations cfg, Func<RelayHub?> hub, Func<double>? now = null, Func<long>? unixNow = null)
    {
        _cfg = cfg;
        _hub = hub;
        _now = now ?? (() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency);
        _unix = unixNow ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    public bool Enabled => _cfg.Enabled;

    /// <summary>The terminal id a cab builds for itself: last byte of its LAN address &lt;&lt; 24 | 0x026400 | 0x40 + seat.</summary>
    public static bool IsCabId(uint cabId, int seat) => seat is >= 1 and <= MaxSeat && (cabId & 0x00ffffff) == (0x026400u | (uint)(0x40 + seat)) && cabId >> 24 != 0;

    /// <summary>The address a cab is shown for the other home's cab: 198.18.(seat).(last byte of its LAN address), see
    /// exvs2-lm-standin PeerAddressRewrite.VirtualAddress.</summary>
    public static string VirtualAddress(uint cabId, int seat) => $"198.18.{seat}.{cabId >> 24}";

    /// <summary>The store the card with this pass id is paired into right now (for its hub passes), or null.</summary>
    public string? StoreFor(string passId)
    {
        lock (_gate)
        {
            Prune();
            return _byPass.TryGetValue(passId, out var p) ? p.Store : null;
        }
    }

    public Answer Request(uint pilotId, uint partner, uint cabId, int seat, string passId)
    {
        if (!_cfg.Enabled) return new(404, "error", "Playing together across homes is off on this server.");
        if (pilotId == 0 || partner == pilotId) return new(400, "error", "Pick a partner other than yourself.");
        if (!IsCabId(cabId, seat)) return new(400, "error", "Your cab's seat isn't set up yet; start the game once and try again.");
        if (_hub() is not { CanHost: true } hub) return new(503, "error", "This server can't connect players across homes right now.");
        var now = _now();
        lock (_gate)
        {
            Prune();
            if (_pairs.TryGetValue(pilotId, out var have))
            {
                // Asking again (a new partner, or the other card) ends the old pair; asking for the same partner gets it again.
                var other = have.Pilots[0] == pilotId ? have.Pilots[1] : have.Pilots[0];
                if (partner == 0 || partner == other) return Paired(hub, have, pilotId, now);
                Drop(have);
            }
            var maxPairs = Math.Clamp(_cfg.MaxPairs, 1, 512);
            if (!_asks.ContainsKey(pilotId) && _asks.Count >= maxPairs * 4)
                return new(503, "error", "Too many partner-store requests are waiting right now; try again in a moment.");
            _asks[pilotId] = new Ask(pilotId, partner, cabId, seat, passId, now);
            Ask? match = null;
            if (partner != 0)
            {
                if (_asks.TryGetValue(partner, out var a) && (a.Partner == pilotId || a.Partner == 0 && _cfg.FindMatchesInvites)) match = a;
            }
            else
            {
                match = _asks.Values.Where(a => a.PilotId != pilotId && (a.Partner == 0 || a.Partner == pilotId)).OrderBy(a => a.At).FirstOrDefault();
            }
            if (match is null) return new(200, "waiting", RetryMs: 1000);
            if (_pairs.Values.Distinct().Count() >= maxPairs)
                return new(503, "error", "Too many partner-store pairs are active right now; try again later.");
            var made = Make(hub, match, _asks[pilotId], now);
            if (made is null) return new(503, "error", "This server can't connect players across homes right now.");
            return Paired(hub, made, pilotId, now);
        }
    }

    /// <summary>Stop asking, or leave the pair (the other side's next ask says the partner left).</summary>
    public bool Cancel(uint pilotId)
    {
        lock (_gate)
        {
            var any = _asks.Remove(pilotId);
            if (_pairs.TryGetValue(pilotId, out var p)) { Drop(p); any = true; }
            return any;
        }
    }

    public int PairCount { get { lock (_gate) return _pairs.Values.Distinct().Count(); } }

    /// <summary>Under _gate. The first to ask (leader) keeps its seat; the other moves to the lowest free seat when they clash.</summary>
    private Pair? Make(RelayHub hub, Ask leader, Ask other, double now)
    {
        if (leader.At > other.At) (leader, other) = (other, leader);
        var seatB = other.Seat;
        if (seatB == leader.Seat) seatB = Enumerable.Range(1, MaxSeat).First(s => s != leader.Seat);
        var cabB = (other.CabId & 0xff000000u) | 0x026400u | (uint)(0x40 + seatB);
        var cabA = leader.CabId;
        uint room;
        do { room = _nextRoom++; if (_nextRoom == 0) _nextRoom = FirstRoomId; } while (_pairs.Values.Any(p => p.RoomId == room));
        var members = new[]
        {
            new RelayMember(0, cabA, VirtualAddress(cabA, leader.Seat), (uint)(48000 + leader.Seat), "", 0, Hard: false, Unreachable: true),
            new RelayMember(1, cabB, VirtualAddress(cabB, seatB), (uint)(48000 + seatB), "", 0, Hard: false, Unreachable: true),
        };
        var minutes = Math.Clamp(_cfg.PairMinutes, 5, 240);
        if (!hub.EnsureHostedSignalOnly(room, members, now, minutes * 60)) return null;
        var store = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var p = new Pair(store, room, new[] { leader.PilotId, other.PilotId }, new[] { cabA, cabB }, new[] { leader.Seat, seatB },
            new[] { leader.PassId, other.PassId }, now, _unix() + minutes * 60);
        foreach (var x in p.Pilots) { _pairs[x] = p; _asks.Remove(x); }
        foreach (var x in p.PassIds) _byPass[x] = p;
        return p;
    }

    private Answer Paired(RelayHub hub, Pair p, uint pilotId, double now)
    {
        var me = p.Pilots[0] == pilotId ? 0 : 1;
        var them = 1 - me;
        var grant = hub.GrantText(p.RoomId, p.CabIds[me], now);
        if (grant is null) { Drop(p); return new(503, "error", "The connection for this pair ran out; ask again."); }
        return new(200, "paired", Store: p.Store, Lm: "pair-" + p.Store, Seat: p.Seats[me], CabId: p.CabIds[me],
            PartnerPilotId: p.Pilots[them], PartnerSeat: p.Seats[them], PartnerCabId: p.CabIds[them], Grant: grant,
            HubHost: string.IsNullOrWhiteSpace(_cfg.HubHost) ? null : _cfg.HubHost.Trim(), HubPort: _cfg.HubPort,
            HubKeyPin: string.IsNullOrWhiteSpace(_cfg.HubKeyPin) ? null : _cfg.HubKeyPin.Trim(), ExpiresUnix: p.ExpiresUnix, RoomId: p.RoomId);
    }

    private void Drop(Pair p)
    {
        foreach (var x in p.Pilots) if (_pairs.TryGetValue(x, out var q) && ReferenceEquals(q, p)) _pairs.Remove(x);
        foreach (var x in p.PassIds) if (_byPass.TryGetValue(x, out var q) && ReferenceEquals(q, p)) _byPass.Remove(x);
    }

    private void Prune()
    {
        var now = _now();
        var wait = Math.Clamp(_cfg.AskSeconds, 5, 600);
        foreach (var a in _asks.Values.Where(a => now - a.At > wait).ToList()) _asks.Remove(a.PilotId);
        var t = _unix();
        foreach (var p in _pairs.Values.Distinct().Where(p => p.ExpiresUnix <= t).ToList()) Drop(p);
    }
}
