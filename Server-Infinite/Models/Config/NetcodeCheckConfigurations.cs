namespace ServerInfinite.Models.Config;

/// <summary>
/// [2026-12-06 netcode active] Per-card check of the cab a card is in (ONLINE_MATCHMAKING.md "Netcode active check").
/// Newer Clients report, with each card's presence, whether the cab's game exe is the original (<c>exeOk</c>), whether the cab's
/// hook turned its netcode on (<c>netActive</c>) and the exe's SHA-256 (<c>exeKey</c>). A card reported <c>false</c> for either is
/// never queued or matched, whatever this section says. This section only decides what a value that is missing means.
/// </summary>
public class NetcodeCheckConfigurations
{
    /// <summary>false (default): a card whose Client reported nothing (an older Client or hook, or no fresh presence) plays as before.
    /// true: both <c>exeOk</c> and <c>netActive</c> must be reported true, so older Clients and hooks can't queue
    /// (turn it on once the players have updated; a card whose Client sends no presence is refused too).</summary>
    public bool RequireNetcodeActive { get; set; } = false;
}
