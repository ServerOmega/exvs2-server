namespace ServerInfinite.Models.Config;

/// <summary>
/// [exvs2-lobbies 2026-11-18] WebUI LM browser + LM picker for the LM relay hub (exvs2-lm-standin relay 0.3.2+).
/// The card server reads the hub's public LM list (no codes, no IPs) and shows a seat map per LM; a signed-in card
/// can pick the LM its own relay should use. The launcher (LM Seats tab) pairs with the card through
/// <c>POST /ui/lms/pair</c> and reads the pick back. Off by default. Nothing here is a secret: the hub token stays in
/// <see cref="TokenFile"/> (path only) and is never read by the web pages or written to a log.
/// </summary>
public class LmBrowserConfigurations
{
    /// <summary>Serve the LM list / picker routes (/ui/lms*). false = 404.</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>Where the LM list comes from: "Cli" (run <see cref="RelayProgram"/> <c>relay list-lms --json</c>; works
    /// with the 0.3.2 hub today), "Http" (GET <see cref="HttpUrl"/>, the proposed hub read-only endpoint) or "File"
    /// (read <see cref="FilePath"/>, same JSON; for tests and demos).</summary>
    public string Source { get; set; } = "Cli";

    /// <summary>Cli: path to Exvs2LmStandin.Host(.exe) 0.3.2-test with --json or newer.</summary>
    public string RelayProgram { get; set; } = "";

    /// <summary>Cli: the hub's HOST:PORT. Never shown on a page or in an API reply.</summary>
    public string HubAddress { get; set; } = "";

    /// <summary>Cli: file holding a relay token the hub accepts (list-only use is fine). Path only.</summary>
    public string TokenFile { get; set; } = "";

    /// <summary>Cli: relay name this server lists as (it never joins an LM).</summary>
    public string ListRelayId { get; set; } = "webui-list";

    /// <summary>Http: the hub's read-only LM list URL (proposed, see docs/LM-BROWSER.md).</summary>
    public string HttpUrl { get; set; } = "";

    /// <summary>File: path to a JSON file in the hub's --json format.</summary>
    public string FilePath { get; set; } = "";

    /// <summary>The LM list is fetched at most once per this many seconds (one tunnel connection each time).</summary>
    public int RefreshSeconds { get; set; } = 10;

    /// <summary>A pick re-checks the hub when the cached list is older than this (seat protection on fresh data).</summary>
    public int PickFreshSeconds { get; set; } = 2;

    /// <summary>One list call may take this long before it counts as a timeout.</summary>
    public int TimeoutSeconds { get; set; } = 15;

    /// <summary>Allow picking a private LM by id + join code. The code is checked with the hub once and never stored.</summary>
    public bool AllowPrivate { get; set; } = true;

    /// <summary>Per-card LM picks and launcher pairings (keyed by an HMAC of the card, never the access code).</summary>
    public string PreferenceFile { get; set; } = "lm_prefs.json";

    /// <summary>Random key for the card reference HMAC; created on first use (user-only file).</summary>
    public string PairSecretFile { get; set; } = "lm_pair_secret.txt";

    /// <summary>Web seat change (exvs2-lm-standin relay 0.3.3+ with seat-control): a file holding the hub's control token
    /// (the hub's --control-token-file; NOT the relay token). Empty = off: clicking a free seat only says which
    /// TERMINAL No. to set in the test menu. Path only; the token is never read by the pages or logged.</summary>
    public string SeatControlTokenFile { get; set; } = "";

    /// <summary>Your relay's seat status (cab seat, setting on/off) is asked at most once per this many seconds.</summary>
    public int SeatStatusSeconds { get; set; } = 8;

    /// <summary>Matchmaking server browser (the same list and /status data as the launcher's server browser).</summary>
    public ServerBrowserConfigurations ServerBrowser { get; set; } = new();
}

/// <summary>[exvs2-lobbies 2026-11-18] WebUI server browser: matchmaking servers probed from this card server.
/// Hosts and IPs are never sent to the browser; rows carry the name, region, status and player totals.</summary>
public class ServerBrowserConfigurations
{
    public bool Enabled { get; set; } = true;

    /// <summary>Servers to list. Url is the matchmaker's base (http://host:port), its /match URL or its /status URL.</summary>
    public List<ServerBrowserEntryConfig> Servers { get; set; } = new();

    /// <summary>Also list the matchmaker this card server uses (OnlineMatching.MatchUrl) when it is not in Servers.</summary>
    public bool IncludeConfiguredMatchmaker { get; set; } = true;

    /// <summary>Probe results are reused for this many seconds (the launcher's minimum refresh is 15 s too).</summary>
    public int ProbeSeconds { get; set; } = 15;

    public int ProbeTimeoutMs { get; set; } = 3000;

    /// <summary>[2026-11-19] "Add server" checks from players (their own list, kept in their browser): probes per
    /// minute per source address. Players can't probe private / loopback / link-local addresses.</summary>
    public int PlayerProbesPerMinute { get; set; } = 12;
}

public class ServerBrowserEntryConfig
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";

    /// <summary>[2026-11-19] Region badge set by the operator (LA, NA, EU, JP, SEA, AU, LAN or short text); empty = from the name.</summary>
    public string Region { get; set; } = "";
}
