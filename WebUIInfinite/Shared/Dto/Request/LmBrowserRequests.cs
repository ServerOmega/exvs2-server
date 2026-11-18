namespace WebUIInfinite.Shared.Dto.Request;

// exvs2-lobbies 2026-11-18: LM picker (web) and launcher pairing. Card credentials go in the POST body, as on every
// other /ui page; they are never put in a URL, a log or a reply.

/// <summary>POST ui/lms/mine: the LM list as this card sees it (your seats as "You", your pick, your pairing).</summary>
public class LmMineRequest : BasicCardRequest
{
}

/// <summary>POST ui/lms/prefer: pick the LM this card's relay should join.</summary>
public class LmPickRequest : BasicCardRequest
{
    /// <summary>LM id from the list (or a private LM's id together with <see cref="JoinCode"/>).</summary>
    public string LmId { get; set; } = "";

    /// <summary>Optional seat 1-16 you plan to use (your cab's TERMINAL No.). Must be free.</summary>
    public int? Seat { get; set; }

    /// <summary>Private LMs only: checked with the hub once, never stored, logged or sent back.</summary>
    public string? JoinCode { get; set; }

    /// <summary>Your cab is playing on another LM: store the pick anyway, applied after that cab leaves.</summary>
    public bool ConfirmMove { get; set; }
}

/// <summary>POST ui/lms/clear: forget this card's pick (the relay goes back to the hub's default LM).</summary>
public class LmClearRequest : BasicCardRequest
{
}

/// <summary>POST ui/lms/pair: the launcher, signed in with this card, tells the server its relay name and reads the
/// card's pick back. Public LMs need no code; for a private pick the launcher uses the join code it already has.</summary>
public class LmPairRequest : BasicCardRequest
{
    /// <summary>1-32 letters, digits, '-', '_' or '.' (the relay's --relay-id).</summary>
    public string RelayName { get; set; } = "";

    /// <summary>Optional: the relay's pair code (its seat-pair.code file), so the web page may change this cab's
    /// TERMINAL No. through the relay. Never logged or returned.</summary>
    public string? SeatCode { get; set; }
}

/// <summary>POST ui/lms/pairweb: pair this card with your relay from the web page, using the pair code the relay shows.
/// The code is checked with the relay (through the hub) before it is saved.</summary>
public class LmWebPairRequest : BasicCardRequest
{
    public string RelayName { get; set; } = "";
    public string PairCode { get; set; } = "";
}

/// <summary>POST ui/lms/seat: set your own cab's TERMINAL No. to a free seat on the LM your paired relay is on. Your
/// relay makes the change (only if you turned it on there, and only while the cab is closed).</summary>
public class LmSeatRequest : BasicCardRequest
{
    public string LmId { get; set; } = "";
    public int Seat { get; set; }
}
