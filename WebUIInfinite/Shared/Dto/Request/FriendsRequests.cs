namespace WebUIInfinite.Shared.Dto.Request;

/// <summary>Friends page: one page of a tab. Card credentials go in the body (never in the URL / request log).</summary>
public class FriendsListRequest : BasicCardRequest
{
    /// <summary>friends | incoming | outgoing | requests | blocked</summary>
    public string Tab { get; set; } = "friends";
    /// <summary>Name (case / width insensitive) or pilot id digits.</summary>
    public string? Q { get; set; }
    /// <summary>name | added | lastPlayed</summary>
    public string Sort { get; set; } = "added";
    /// <summary>asc | desc (empty = natural order for the sort)</summary>
    public string? Dir { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;
}

/// <summary>Send a friend request or block by pilot id (the add forms).</summary>
public class FriendsTargetRequest : BasicCardRequest
{
    public uint PilotId { get; set; }
    public bool DeleteTagTeams { get; set; }
}

/// <summary>Accept / decline / remove / block / unblock one or many (bulk select, at most 100).</summary>
public class FriendsBulkRequest : BasicCardRequest
{
    public List<uint> PilotIds { get; set; } = new();
    /// <summary>Remove / block only: also delete the online tag teams you share with them.</summary>
    public bool DeleteTagTeams { get; set; }
}
