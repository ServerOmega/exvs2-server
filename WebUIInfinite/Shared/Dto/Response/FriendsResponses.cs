namespace WebUIInfinite.Shared.Dto.Response;

public class FriendItem
{
    public uint PilotId { get; set; }
    public string Name { get; set; } = "";
    /// <summary>friend | incoming | outgoing | blocked</summary>
    public string Kind { get; set; } = "friend";
    public DateTime AddedUtc { get; set; }
    public DateTime? LastPlayedUtc { get; set; }
    /// <summary>game | web</summary>
    public string Source { get; set; } = "";
    public bool HasTagTeam { get; set; }
    /// <summary>[2026-11-23] Opaque profile key when this player is sharing a profile; omitted otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileKey { get; set; }
}

public class FriendTabCounts
{
    public int Friends { get; set; }
    public int Incoming { get; set; }
    public int Outgoing { get; set; }
    public int Blocked { get; set; }
}

public class FriendsListResponse
{
    public bool Success { get; set; }
    public string? Message { get; set; }
    public uint YourPilotId { get; set; }
    public string YourName { get; set; } = "";
    public string Tab { get; set; } = "friends";
    public string Sort { get; set; } = "added";
    public string Dir { get; set; } = "desc";
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;
    public int Total { get; set; }
    public int TotalPages { get; set; } = 1;
    public List<FriendItem> Items { get; set; } = new();
    public FriendTabCounts Counts { get; set; } = new();
}

public class FriendActionResult
{
    public uint PilotId { get; set; }
    /// <summary>Sent, AlreadyPending, BecameFriends, AlreadyFriends, Accepted, Removed, NotFound, Blocked, AlreadyBlocked,
    /// Unblocked, RefusedBlocked, RefusedYouBlocked, RefusedSelf, RefusedInvalid, RefusedLimit</summary>
    public string Result { get; set; } = "";
    public bool Ok { get; set; }
    public bool TagTeamCreated { get; set; }
}

public class FriendsActionResponse
{
    public bool Success { get; set; }
    public string? Message { get; set; }
    public List<FriendActionResult> Results { get; set; } = new();
    public int TagTeamsCreated { get; set; }
    public int TagTeamsDeleted { get; set; }
}
