namespace ServerInfinite.Matchmaking;

public sealed partial class Matchmaker
{
    /// <summary>
    /// [2026-12-20 players list P2P ping] The fresh measured cab-to-cab RTT on file between two pilots (post-battle
    /// <c>POST /tag/room/peer-rtt</c>, live or pre-battle pings), with its age in seconds. Null when there is none or it is
    /// older than <see cref="PingAwarePeerTtlSeconds"/>. Read-only: an expired sample is left for the pairing lookups to drop.
    /// </summary>
    public (double RttMs, double AgeSeconds)? PeerRttSample(uint amA, uint amB, double now)
    {
        if (amA == 0 || amB == 0 || amA == amB || PingAwarePeerTtlSeconds <= 0) return null;
        var ka = PeerRttKey(amA);
        var kb = PeerRttKey(amB);
        if (ka.Length == 0 || kb.Length == 0) return null;
        var key = string.CompareOrdinal(ka, kb) < 0 ? (ka, kb) : (kb, ka);
        lock (_gate)
        {
            if (!_peerRtt.TryGetValue(key, out var v)) return null;
            var age = now - v.At;
            if (age > PingAwarePeerTtlSeconds) return null;
            return (v.Rtt, Math.Max(0, age));
        }
    }
}
