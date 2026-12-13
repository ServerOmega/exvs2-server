namespace ServerInfinite.Models.Config;

/// <summary>
/// [2026-12-06 netcode active] Per-card check of the cab a card is in (ONLINE_MATCHMAKING.md "Netcode active check").
/// Newer Clients report, with each card's presence, whether the cab's game exe is the original (<c>exeOk</c>), whether the cab's
/// hook turned its netcode on (<c>netActive</c>) and the exe's SHA-256 (<c>exeKey</c>). A card reported <c>false</c> for either is
/// never queued or matched, whatever this section says. [2026-12-10] <c>hookOk</c> (the cab's hook DLL is on the approved list) and
/// <c>readerOk</c> (its bngrw.dll is a supported one) work the same way: a card reported <c>false</c> for either is refused, like a
/// modified exe. This section only decides what a value that is missing means.
/// </summary>
public class NetcodeCheckConfigurations
{
    /// <summary>false (default): a card whose Client reported nothing (an older Client or hook, or no fresh presence) plays as before.
    /// true: both <c>exeOk</c> and <c>netActive</c> must be reported true, so older Clients and hooks can't queue
    /// (turn it on once the players have updated; a card whose Client sends no presence is refused too).</summary>
    public bool RequireNetcodeActive { get; set; } = false;

    /// <summary>[2026-12-10] false (default): a card whose Client didn't report <c>hookOk</c> / <c>readerOk</c> (a Client from before the
    /// file checks were reported) plays as before. true: both must be reported true. Turn it on only after the players have updated.</summary>
    public bool RequireFileChecks { get; set; } = false;

    /// <summary>[2026-12-13] Lowest EXVS2 Client version that may search here, such as <c>"0.1.0-pre.12"</c>. Empty (default) = off.
    /// A card whose Client reported a lower <c>clientVersion</c> in presence is refused like a failed check (reason <c>client_outdated</c>,
    /// and the presence reply asks it to update). Numbers in a pre-release compare as numbers, <c>+build</c> is ignored, and only
    /// <c>exvs2-client</c> versions are judged: a value that is missing or unreadable (or another product's) is never refused. Peers' players
    /// are kept out of rooms here too once their server sends <c>clientVersion</c> with its tickets (see <see cref="RequireRemoteNetcode"/>).</summary>
    public string MinClientVersion { get; set; } = "";

    /// <summary>[2026-12-13] false (default): a search ticket from a peer server that carries no netcode fingerprint or Client version
    /// (an older peer) plays as before. true: every human on such a ticket must carry a netcode fingerprint (and a Client version while
    /// <see cref="MinClientVersion"/> is set), or the ticket is kept out of rooms here. Turn it on only once every peer has updated: it cuts off
    /// players from a peer that sends neither.</summary>
    public bool RequireRemoteNetcode { get; set; } = false;
}
