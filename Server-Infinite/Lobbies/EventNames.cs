namespace ServerInfinite.Lobbies;

/// <summary>Event names (schema v1). Stage order for one cabinet in one match is the order below.</summary>
public static class EventNames
{
    public const string CardInsert = "card_insert";
    public const string QueueStart = "queue_start";
    public const string QueueStop = "queue_stop";
    public const string RoomCreated = "room_created";
    public const string MatchFound = "match_found";
    public const string LoadStart = "load_start";
    public const string PeerConnect = "peer_connect";
    public const string LoadEnd = "load_end";
    public const string BattleStart = "battle_start";
    public const string ResultSaved = "result_saved";
    public const string Disconnect = "disconnect";
    public const string RoomEnded = "room_ended";
    public const string GapWarning = "gap_warning";
    public const string LogDropped = "log_dropped";

    public static readonly string[] All =
    {
        CardInsert, QueueStart, QueueStop, RoomCreated, MatchFound, LoadStart, PeerConnect, LoadEnd, BattleStart,
        ResultSaved, Disconnect, RoomEnded, GapWarning, LogDropped,
    };
}
