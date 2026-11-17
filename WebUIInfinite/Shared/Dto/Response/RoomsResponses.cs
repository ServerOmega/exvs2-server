namespace WebUIInfinite.Shared.Dto.Response;

public class RoomMemberItem
{
    public uint PilotId { get; set; }
    public string Name { get; set; } = "";
    public bool IsOwner { get; set; }
    public bool IsYou { get; set; }
}

public class RoomItem
{
    public uint RoomId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string OwnerName { get; set; } = "";
    public uint OwnerPilotId { get; set; }
    public bool IsOwner { get; set; }
    public uint TagType { get; set; }
    public uint MatchingType { get; set; }
    public int MemberCount { get; set; }
    public uint MemberLimit { get; set; }
    /// <summary>"HH:mm" in the room time zone.</summary>
    public string Start { get; set; } = "";
    public string End { get; set; } = "";
    public bool OpenNow { get; set; }
    /// <summary>This card's pick for the cab (LM RegisterRoom, or web create / join / "Use this room"); only set
    /// while the room is open.</summary>
    public bool Selected { get; set; }
    public uint ClassIdMin { get; set; }
    public uint ClassIdMax { get; set; }
    public uint GradeIdMin { get; set; }
    public uint GradeIdMax { get; set; }
    public uint WinRateUpper { get; set; }
    public uint WinRateLower { get; set; }
    public uint RuleType { get; set; }
    public uint FesRuleType { get; set; }
    public uint Comment { get; set; }
    public uint Timer { get; set; }
    public bool RevengeFlag { get; set; }
    public bool RandomStageOnly { get; set; }
    public List<RoomMemberItem> Members { get; set; } = new();
}

public class RoomsListResponse
{
    public bool Success { get; set; }
    public string? Message { get; set; }
    public uint YourPilotId { get; set; }
    public string YourName { get; set; } = "";
    /// <summary>Room time zone id and the current time / day reset there ("HH:mm").</summary>
    public string TimeZone { get; set; } = "";
    public string Now { get; set; } = "";
    public string DayEnd { get; set; } = "";
    public int MaxRoomsPerOwner { get; set; }
    public uint MaxMembers { get; set; }
    /// <summary>Default class range for new rooms.</summary>
    public uint DefaultClassIdMin { get; set; } = 1;
    public uint DefaultClassIdMax { get; set; } = 4;
    /// <summary>This card's solo / team class (1-4, 0 = none yet).</summary>
    public uint YourSoloClass { get; set; }
    public uint YourTeamClass { get; set; }
    public List<RoomItem> Rooms { get; set; } = new();
}

public class RoomActionResponse
{
    public bool Success { get; set; }
    /// <summary>Ok, NotFound, Full, Limit, Invalid, NotOwner, NotAllowed, ...</summary>
    public string Status { get; set; } = "";
    public string? Message { get; set; }
    public RoomItem? Room { get; set; }
    /// <summary>Create / join / select: the room is now this card's pick for the cab.</summary>
    public bool Selected { get; set; }
}
