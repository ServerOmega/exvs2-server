namespace ServerInfinite.Models.Config;

/// <summary>
/// [exvs2-lobbies 2026-11-17] Custom Match rooms (カスタムマッチ). The Live Monitor's "カスタムマッチのルーム検索" sends
/// LoadRoom (418) with the touched card and RegisterRoom (419) when a room is picked. Officially rooms are made and
/// joined on vsmobile; here the launcher stands in for vsmobile (room codes) and the room registry lives with the
/// shared matchmaker under /tag/rooms (same X-Tag-Secret / LAN-only guard as /tag). No public-queue fallback, no CPU fill.
/// </summary>
public class CustomRoomConfigurations
{
    /// <summary>Answer LoadRoom / RegisterRoom. false = the old "Unhandled case" ErrServer reply.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>true = keep the room registry in this process (single-PC tests: only this card server is swapped).
    /// false = use the matchmaker's /tag/rooms (OnlineTag.InviteUrl or OnlineMatching.MatchUrl), or this process when
    /// neither URL is set.</summary>
    public bool LocalStore { get; set; } = false;

    /// <summary>JSON state file for the registry (when it lives in this process).</summary>
    public string StateFile { get; set; } = "custom_rooms.json";

    /// <summary>EXPERIMENTAL, off by default: send PreLoadCard.matching_tag (room id, tag/matching type, world_id) for a
    /// card that picked a room today on the LM. The cabinet's world override path is static analysis only.</summary>
    public bool SendMatchingTag { get; set; } = false;

    /// <summary>Default world_id for solo rooms (matching_type 1) and team rooms (matching_type 2). The matchmaker
    /// hard-buckets the tag worlds 6, 7, 24, 26, 27, 32, 33.</summary>
    public uint SoloWorldId { get; set; } = 6;
    public uint TeamWorldId { get; set; } = 7;

    /// <summary>Rooms close at this local hour (0-23) on the day they were made (or the next day once it has passed).</summary>
    public int DayResetHour { get; set; } = 0;

    /// <summary>Time zone for the day reset (IANA or Windows id). Empty = the server's local zone.</summary>
    public string TimeZone { get; set; } = "";

    /// <summary>Member cap per room (LoadRoom.member_limit).</summary>
    public uint MaxMembers { get; set; } = 32;

    /// <summary>Open rooms one owner may have at a time.</summary>
    public int MaxRoomsPerOwner { get; set; } = 3;

    /// <summary>Rooms one card may be a member of at a time (the LM lists them all).</summary>
    public int MaxRoomsPerPilot { get; set; } = 10;

    /// <summary>Web UI join: refuse a card whose class (solo class for solo rooms, team class for team rooms, the higher
    /// of the two for mix) is outside the room's class range. The game itself never checks it (LM display only).</summary>
    public bool EnforceClassRange { get; set; } = true;

    /// <summary>Creating or joining a room on the web page also picks it for the cab (like RegisterRoom on the LM),
    /// so the LM visit is optional. The LM's pick still overrides.</summary>
    public bool WebSelectsRoom { get; set; } = true;

    /// <summary>Show the Rooms page in the card web UI (ui/rooms). The LM handlers follow <see cref="Enabled"/>.</summary>
    public bool WebUi { get; set; } = true;

    /// <summary>Default class bounds for new rooms (1 = Pilot, 2 = Valiant, 3 = Ace, 4 = Over).</summary>
    public uint ClassIdMin { get; set; } = 1;
    public uint ClassIdMax { get; set; } = 4;
}
