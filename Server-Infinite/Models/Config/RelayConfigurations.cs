namespace ServerInfinite.Models.Config;

/// <summary>
/// [2026-12-09 relay fallback] Per-room UDP relay inside the matchmaker (docs/RELAY-FALLBACK.md). A cab whose hook and
/// Client support it registers with the relay; a pair of cabs that can't reach each other directly (CGNAT, strict NAT)
/// sends its game traffic through it, every other pair stays direct. Cabs and servers without relay support play
/// direct as before. On by default; needs <see cref="Port"/> open for UDP in the firewall (without it nothing is relayed).
/// </summary>
public class RelayConfigurations
{
    public bool Enabled { get; set; } = true;
    /// <summary>UDP port of the relay (one port for every room).</summary>
    public int Port { get; set; } = 28093;
    /// <summary>Address cabs send relay traffic to (an IPv4 literal). Empty = OnlineMatching.StunHost when that is an IPv4
    /// literal; with neither, no grants are handed out (direct play only).</summary>
    public string PublicIp { get; set; } = "";
    /// <summary>Local address to bind. Empty = any.</summary>
    public string BindIp { get; set; } = "";
    /// <summary>File holding the random relay secret (created on first run, relative to the content root).</summary>
    public string SecretFile { get; set; } = "relay-secret.bin";
    /// <summary>Start a pair on the relay at once when it can't connect directly (a seat with no public address or a
    /// carrier-grade NAT address, or both seats behind port-changing NATs). Others start direct and switch only on failure.</summary>
    public bool RelayFirstPrediction { get; set; } = true;
    /// <summary>A room's relay session ends this long after the room formed (s).</summary>
    public int SessionMaxSeconds { get; set; } = 1800;
    public int MaxSessions { get; set; } = 1024;
    /// <summary>Per cab per room: datagrams per second and bytes per second the relay forwards.</summary>
    public int PacketsPerSecondPerLeg { get; set; } = 250;
    public int BytesPerSecondPerLeg { get; set; } = 49152;
    /// <summary>One line per relay session when it ends (seats and counts only).</summary>
    public bool LogSessions { get; set; } = true;
}
