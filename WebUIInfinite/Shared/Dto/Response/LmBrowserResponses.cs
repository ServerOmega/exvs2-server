namespace WebUIInfinite.Shared.Dto.Response;

// exvs2-lobbies 2026-11-18: server browser + LM list with seats + LM picker. These replies never hold hub tokens, join
// codes, IP addresses, hosts, pcb serials or card data. Other homes' relay names are masked ("ho•••a").

/// <summary>GET ui/servers: matchmaking servers (same data as the launcher's server browser, without hosts).</summary>
public class ServerBrowserResponse
{
    public bool Success { get; set; }
    public string Status { get; set; } = "";
    public string? Message { get; set; }
    public int RefreshSeconds { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public List<ServerBrowserItem> Servers { get; set; } = new();
}

public class ServerBrowserItem
{
    public string Name { get; set; } = "";
    public string RegionCode { get; set; } = "";
    public string RegionLabel { get; set; } = "";
    /// <summary>Online / Offline / Unknown (answered, no /status) / NoAddress.</summary>
    public string Reachability { get; set; } = "";
    /// <summary>Round trip from this card server (not from your browser).</summary>
    public int? PingMs { get; set; }
    public int SignalBars { get; set; }
    public int? Online { get; set; }
    public int? Searching { get; set; }
    public int? InMatch { get; set; }
    public int? Matches { get; set; }
    public string? Version { get; set; }
    public string? Service { get; set; }
    public DateTime? UpdatedAt { get; set; }
    /// <summary>This card server's OnlineMatching.MatchUrl points here.</summary>
    public bool InUse { get; set; }
    public bool RateLimited { get; set; }
    /// <summary>[2026-11-19] In the operator's shared list (Settings): the operator can edit it and its region.</summary>
    public bool Listed { get; set; }
    /// <summary>[2026-11-19] Set by the web page only: from this browser's own "My servers" list.</summary>
    public bool Mine { get; set; }
}

/// <summary>GET ui/lms (public) and POST ui/lms/mine (signed-in card).</summary>
public class LmListResponse
{
    public bool Success { get; set; }
    /// <summary>Ok / Disabled / HubDown / Invalid.</summary>
    public string Status { get; set; } = "";
    public string? Message { get; set; }
    /// <summary>The hub didn't answer the last refresh; this is the last good list.</summary>
    public bool Stale { get; set; }
    public DateTime? UpdatedUtc { get; set; }
    public int RefreshSeconds { get; set; }
    public List<LmItem> Lms { get; set; } = new();
    /// <summary>Only on ui/lms/mine.</summary>
    public LmPairingInfo? You { get; set; }
}

public class LmItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public int Cabs { get; set; }
    public int MaxCabs { get; set; }
    public int SeatsFree { get; set; }
    public int Relays { get; set; }
    /// <summary>Shared = one store across homes (seat numbers clash across homes); isolated = each home its own store.</summary>
    public bool Shared { get; set; }
    public bool IsDefault { get; set; }
    /// <summary>Only for your own private pick on ui/lms/mine (private LMs are never in the public list).</summary>
    public bool IsPrivate { get; set; }
    public bool IsYourPick { get; set; }
    /// <summary>One of your cabs is on this LM right now.</summary>
    public bool YouAreHere { get; set; }
    /// <summary>Seats 1-16 in order.</summary>
    public List<LmSeatItem> Seats { get; set; } = new();
    /// <summary>Cabs not on a standard seat port (seat unknown).</summary>
    public List<LmSeatItem> OtherCabs { get; set; } = new();
}

public class LmSeatItem
{
    public int? Seat { get; set; }
    /// <summary>Free / Taken / Held / Yours / Full (same states as the launcher's LM Seats tab).</summary>
    public string State { get; set; } = "";
    /// <summary>"You", or another home's masked relay name. Null when free.</summary>
    public string? Who { get; set; }
    public DateTime? SinceUtc { get; set; }
    public bool CanPick { get; set; }
}

public class LmPairingInfo
{
    /// <summary>A launcher signed in with this card and told the server its relay name.</summary>
    public bool Paired { get; set; }
    /// <summary>Your own relay name (only ever sent to you).</summary>
    public string? RelayName { get; set; }
    public DateTime? PairedUtc { get; set; }
    public string? PickLmId { get; set; }
    public string? PickLmName { get; set; }
    public int? PickSeat { get; set; }
    public bool PickIsPrivate { get; set; }
    /// <summary>Your cab was playing elsewhere when you picked: the launcher switches after it leaves.</summary>
    public bool ApplyWhenIdle { get; set; }
    public DateTime? PickUtc { get; set; }
    /// <summary>Where your relay's cabs are seated right now (from the hub list).</summary>
    public string? PlayingLmId { get; set; }
    public List<int> PlayingSeats { get; set; } = new();

    /// <summary>Web seat change for your relay: Unavailable (not set up on this server), NotPaired, NeedCode (paired
    /// without the relay's pair code), On, Off (turned off in your relay), NotConfigured (relay doesn't know the cab's
    /// settings file), PairCodeWrong, RelayOffline, Unsupported (relay too old), HubDown.</summary>
    public string SeatChange { get; set; } = "Unavailable";
    /// <summary>The TERMINAL No. your cab is set to (from your relay; only when seat change is On).</summary>
    public int? CabSeat { get; set; }
    public bool CabRunning { get; set; }
    /// <summary>The LM your relay is on right now (seats you can click are on this LM).</summary>
    public string? RelayLmId { get; set; }
}

/// <summary>POST ui/lms/seat.</summary>
public class LmSeatChangeResponse
{
    public bool Success { get; set; }
    /// <summary>Ok / Invalid / NotPaired / NeedCode / Unavailable / SeatChangeOff / NotConfigured / CabRunning /
    /// PairCodeWrong / RelayOffline / Unsupported / WrongLm / SeatTaken / SeatHeld / LmFull / Timeout / HubDown / Failed.</summary>
    public string Status { get; set; } = "";
    public string? Message { get; set; }
    public int? Seat { get; set; }
    public int? HoldSeconds { get; set; }
    public LmPairingInfo? You { get; set; }
}

/// <summary>POST ui/lms/prefer and ui/lms/clear.</summary>
public class LmPickResponse
{
    public bool Success { get; set; }
    /// <summary>Ok / Cleared / Invalid / NotFound / SeatTaken / SeatHeld / LmFull / CabPlaying / WrongCode / PrivateOff /
    /// HubDown / Disabled.</summary>
    public string Status { get; set; } = "";
    public string? Message { get; set; }
    public LmPairingInfo? You { get; set; }
}

/// <summary>POST ui/lms/pair (launcher).</summary>
public class LmPairResponse
{
    public bool Success { get; set; }
    /// <summary>Ok / Invalid / Disabled.</summary>
    public string Status { get; set; } = "";
    public string? Message { get; set; }
    /// <summary>The card's pick, or null = the hub's default LM / the launcher's own choice.</summary>
    public string? LmId { get; set; }
    public bool IsPrivate { get; set; }
    public int? Seat { get; set; }
    public bool ApplyWhenIdle { get; set; }
    public DateTime? PickUtc { get; set; }
}
