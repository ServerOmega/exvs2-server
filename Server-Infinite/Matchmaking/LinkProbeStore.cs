using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Matchmaking;

/// <summary>Probe statistics over the window (no addresses).</summary>
/// <param name="RttMs">[2026-11-20 quality] Median RTT to this matchmaker over the window (0 = no answered probe).</param>
public readonly record struct LinkStats(int Answered, int Lost, double JitterMs, double SpikeMs, double LossPercent, ProbeVerdict Verdict, double RttMs = 0);

/// <summary>
/// [exvs2-lobbies 2026-11-20] Server-side link probes for the connection filter. The Client opens a session with a
/// token this server issued (POST /tag/presence reply) by sending HELLO over UDP; the server then sends PING packets
/// with random nonces to the endpoint that said HELLO and times the PONG echoes itself. The Client can only echo, so it
/// can add delay but cannot make a jittery / lossy (Wi-Fi) link look stable. Packets (25 bytes, all types):
/// "XLP1" | type (1 = hello, 2 = ping, 3 = pong) | 16-byte token | 4-byte nonce (big endian).
/// Pings are never larger than the hello that opened the session and are sent only to its source, at
/// <see cref="LinkProbeConfigurations.IntervalMs"/>, so the service can't be used as an amplifier. Thread-safe.
/// </summary>
public sealed class LinkProbeStore
{
    public const int PacketSize = 25;
    public const byte Hello = 1, Ping = 2, Pong = 3;
    private static readonly byte[] Magic = "XLP1"u8.ToArray();

    private readonly LinkProbeConfigurations _o;
    private readonly object _gate = new();
    private readonly Dictionary<string, Session> _sessions = new();

    private sealed class Session
    {
        public required byte[] Token;
        public double Created;
        public IPEndPoint? Peer;
        public double LastHello = double.NegativeInfinity;
        public double NextPing;
        public readonly Dictionary<uint, double> Outstanding = new();
        public readonly List<(double At, double RttMs)> Samples = new();
        public readonly List<double> LostAt = new();
        public (double At, LinkStats Stats)? Cached;
        /// <summary>[2026-11-20] Presence source IP the session belongs to (null = not bound, e.g. tests).</summary>
        public IPAddress? AllowedIp;
        public uint OwnerPilot;
    }

    /// <summary>HELLOs refused because they came from another IP than the presence (diagnostics / tests).</summary>
    public int RejectedHellos { get; private set; }

    private static IPAddress Norm(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;

    /// <summary>
    /// [2026-11-20] Keep <paramref name="requested"/> for this pilot if it is known, owned by the same pilot (or
    /// unowned) and bound to the same presence IP; otherwise issue a new session. Binds the session to the pilot and IP.
    /// </summary>
    public string Claim(string? requested, uint pilotId, IPAddress? source, double now)
    {
        var ip = source is null ? null : Norm(source);
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(requested) && _sessions.TryGetValue(requested.Trim().ToLowerInvariant(), out var s)
                && (s.OwnerPilot == 0 || s.OwnerPilot == pilotId)
                && (!_o.RequireSameIp || s.AllowedIp is null || ip is null || s.AllowedIp.Equals(ip)))
            {
                s.OwnerPilot = pilotId;
                if (ip is not null) s.AllowedIp = ip;
                return requested.Trim().ToLowerInvariant();
            }
        }
        var key = NewSession(now);
        lock (_gate)
            if (_sessions.TryGetValue(key, out var n)) { n.OwnerPilot = pilotId; n.AllowedIp = ip; }
        return key;
    }

    public LinkProbeStore(LinkProbeConfigurations? options = null) { _o = options ?? new LinkProbeConfigurations(); }

    public LinkProbeConfigurations Options => _o;

    public int Count { get { lock (_gate) return _sessions.Count; } }

    /// <summary>A fresh session token (32 hex chars). Old idle sessions are dropped first.</summary>
    public string NewSession(double now)
    {
        var token = RandomNumberGenerator.GetBytes(16);
        var key = Convert.ToHexString(token).ToLowerInvariant();
        lock (_gate)
        {
            Sweep(now);
            if (_sessions.Count >= Math.Max(1, _o.MaxSessions))
            {
                var oldest = _sessions.OrderBy(kv => Math.Max(kv.Value.Created, kv.Value.LastHello)).First().Key;
                _sessions.Remove(oldest);
            }
            _sessions[key] = new Session { Token = token, Created = now };
        }
        return key;
    }

    public bool Has(string? session)
    {
        if (string.IsNullOrWhiteSpace(session)) return false;
        lock (_gate) return _sessions.ContainsKey(session.Trim().ToLowerInvariant());
    }

    public static byte[] Packet(byte type, ReadOnlySpan<byte> token, uint nonce)
    {
        var p = new byte[PacketSize];
        Magic.CopyTo(p, 0);
        p[4] = type;
        token.CopyTo(p.AsSpan(5, 16));
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(21, 4), nonce);
        return p;
    }

    public static bool TryParse(ReadOnlySpan<byte> p, out byte type, out string session, out uint nonce)
    {
        type = 0; session = ""; nonce = 0;
        if (p.Length != PacketSize || !p[..4].SequenceEqual(Magic)) return false;
        type = p[4];
        session = Convert.ToHexString(p.Slice(5, 16)).ToLowerInvariant();
        nonce = BinaryPrimitives.ReadUInt32BigEndian(p.Slice(21, 4));
        return type is Hello or Ping or Pong;
    }

    /// <summary>Handle one received datagram. Unknown tokens and pongs from another endpoint are ignored.</summary>
    public void Receive(ReadOnlySpan<byte> data, IPEndPoint from, double now)
    {
        if (!TryParse(data, out var type, out var key, out var nonce)) return;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(key, out var s)) return;
            if (type == Hello)
            {
                if (_o.RequireSameIp && s.AllowedIp is not null && !s.AllowedIp.Equals(Norm(from.Address))) { RejectedHellos++; return; }
                if (s.Peer is null || !s.Peer.Equals(from))
                {
                    // a new source (NAT rebind, other PC): start over so its numbers are its own
                    s.Peer = new IPEndPoint(from.Address, from.Port);
                    s.Outstanding.Clear(); s.Samples.Clear(); s.LostAt.Clear(); s.Cached = null;
                    s.NextPing = now;
                }
                s.LastHello = now;
            }
            else if (type == Pong)
            {
                if (s.Peer is null || !s.Peer.Equals(from)) return;
                if (!s.Outstanding.Remove(nonce, out var sent)) return;   // unknown / late / duplicate nonce
                var rtt = (now - sent) * 1000.0;
                if (rtt > _o.LostAfterMs) { s.LostAt.Add(now); return; }
                s.Samples.Add((now, rtt));
                s.Cached = null;
            }
        }
    }

    /// <summary>Pings due now (endpoint + packet). Records each nonce's send time.</summary>
    public List<(IPEndPoint To, byte[] Packet)> DuePings(double now)
    {
        var due = new List<(IPEndPoint, byte[])>();
        var interval = Math.Max(20, _o.IntervalMs) / 1000.0;
        lock (_gate)
        {
            Sweep(now);
            foreach (var s in _sessions.Values)
            {
                if (s.Peer is null || now - s.LastHello > _o.SessionIdleSeconds) continue;
                ExpireLost(s, now);
                if (now < s.NextPing) continue;
                s.NextPing = Math.Max(s.NextPing + interval, now - interval);   // no burst catch-up
                if (s.Outstanding.Count > 64) continue;   // peer stopped answering: don't pile up
                uint nonce;
                do nonce = BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4)); while (s.Outstanding.ContainsKey(nonce));
                s.Outstanding[nonce] = now;
                due.Add((s.Peer, Packet(Ping, s.Token, nonce)));
            }
        }
        return due;
    }

    private void ExpireLost(Session s, double now)
    {
        var limit = _o.LostAfterMs / 1000.0;
        List<uint>? gone = null;
        foreach (var kv in s.Outstanding)
            if (now - kv.Value > limit) (gone ??= new()).Add(kv.Key);
        if (gone is null) return;
        foreach (var n in gone) { s.LostAt.Add(s.Outstanding[n]); s.Outstanding.Remove(n); }
        s.Cached = null;
    }

    /// <summary>Statistics and verdict for a session over the window.</summary>
    public LinkStats Stats(string? session, double now)
    {
        if (string.IsNullOrWhiteSpace(session)) return new(0, 0, 0, 0, 0, ProbeVerdict.None);
        lock (_gate)
        {
            if (!_sessions.TryGetValue(session.Trim().ToLowerInvariant(), out var s)) return new(0, 0, 0, 0, 0, ProbeVerdict.None);
            if (s.Peer is null || now - s.LastHello > _o.SessionIdleSeconds) return new(0, 0, 0, 0, 0, ProbeVerdict.None);
            if (s.Cached is { } c && now - c.At < 1) return c.Stats;
            ExpireLost(s, now);
            var from = now - Math.Max(1, _o.WindowSeconds);
            s.Samples.RemoveAll(x => x.At < from);
            s.LostAt.RemoveAll(x => x < from);
            var st = Evaluate(s.Samples.Select(x => x.RttMs).ToList(), s.LostAt.Count, _o);
            s.Cached = (now, st);
            return st;
        }
    }

    /// <summary>The verdict from answered RTTs (in send order) and a lost count. Pure; used by tests.</summary>
    public static LinkStats Evaluate(IReadOnlyList<double> rtts, int lost, LinkProbeConfigurations o)
    {
        var total = rtts.Count + lost;
        double jitter = 0, spike = 0;
        if (rtts.Count >= 2)
        {
            double sum = 0;
            for (var i = 1; i < rtts.Count; i++) sum += Math.Abs(rtts[i] - rtts[i - 1]);
            jitter = sum / (rtts.Count - 1);
            var sorted = rtts.OrderBy(x => x).ToList();
            spike = Percentile(sorted, 0.95) - Percentile(sorted, 0.5);
        }
        var loss = total == 0 ? 0 : 100.0 * lost / total;
        ProbeVerdict v;
        if (total < Math.Max(1, o.MinSamples)) v = ProbeVerdict.Pending;
        else if ((loss > o.MaxLossPercent && lost >= Math.Max(1, o.MinLostForVerdict)) || jitter > o.MaxJitterMs || spike > o.MaxSpikeMs) v = ProbeVerdict.WirelessLike;
        else v = ProbeVerdict.WiredLike;
        var median = rtts.Count == 0 ? 0 : Percentile(rtts.OrderBy(x => x).ToList(), 0.5);
        return new(rtts.Count, lost, Math.Round(jitter, 2), Math.Round(spike, 2), Math.Round(loss, 2), v, Math.Round(median, 1));
    }

    private static double Percentile(List<double> sorted, double q)
    {
        if (sorted.Count == 0) return 0;
        var pos = q * (sorted.Count - 1);
        var lo = (int)Math.Floor(pos);
        var hi = (int)Math.Ceiling(pos);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
    }

    private void Sweep(double now)
    {
        List<string>? gone = null;
        foreach (var kv in _sessions)
        {
            var last = Math.Max(kv.Value.Created, kv.Value.LastHello);
            if (now - last > Math.Max(5, _o.SessionIdleSeconds)) (gone ??= new()).Add(kv.Key);
        }
        if (gone != null) foreach (var k in gone) _sessions.Remove(k);
    }
}
