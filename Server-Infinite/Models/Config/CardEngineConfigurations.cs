namespace ServerInfinite.Models.Config;

/// <summary>
/// Which card server answers the cabinets' game requests (POST /). See docs/CARD-ENGINE.md.
/// <list type="bullet">
/// <item><c>Legacy</c> (default): the card handlers in this project, exactly as before.</item>
/// <item><c>CleanRoom</c>: our own card server (ServerOmega/exvs2-client, exvs2-card-server, GPL-3.0), the same code
/// the EXVS2 Client runs on each player's PC, with its own card database in <see cref="DataDir"/>.</item>
/// </list>
/// Matchmaking, federation, friends, leaderboards and the web UI keep running in this process in both modes.
/// </summary>
public class CardEngineConfigurations
{
    public const string Legacy = "Legacy";
    public const string CleanRoom = "CleanRoom";

    /// <summary><c>Legacy</c> or <c>CleanRoom</c>. Anything else is treated as <c>Legacy</c>.</summary>
    public string Mode { get; set; } = Legacy;

    /// <summary>Optional settings file in the card server's own format (cardserver.json): game tables path, class
    /// rate, card defaults. Missing = built-in defaults. Matchmaking addresses left empty there come from this file's
    /// OnlineMatching / OnlineTag sections.</summary>
    public string ConfigPath { get; set; } = "Configurations/cardserver.json";

    /// <summary>Folder for the card server's database (cardserver.db). Relative paths are from the working directory.</summary>
    public string DataDir { get; set; } = "CardData";

    /// <summary>On the first start in CleanRoom mode (no cards in <see cref="DataDir"/> yet), import every card from
    /// ServerInfinite.db so players keep their cards, pilot ids and leaderboard rows. The legacy database is only read
    /// (from a private copy) and never changed.</summary>
    public bool ImportOnFirstRun { get; set; } = true;

    /// <summary>The legacy card database imported on the first run.</summary>
    public string LegacyDatabase { get; set; } = "ServerInfinite.db";

    public bool IsCleanRoom => string.Equals(Mode?.Trim(), CleanRoom, StringComparison.OrdinalIgnoreCase)
                               || string.Equals(Mode?.Trim(), "clean-room", StringComparison.OrdinalIgnoreCase);
}
