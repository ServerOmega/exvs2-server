namespace WebUIInfinite.Shared.Dto.Request;

/// <summary>Rooms page: list this card's rooms for today. Card credentials go in the body.</summary>
public class RoomsListRequest : BasicCardRequest
{
}

/// <summary>Create a Custom Match room. Times are "HH:mm" in the server's room time zone ("" = now / day reset).</summary>
public class RoomCreateRequest : BasicCardRequest
{
    public string Name { get; set; } = "";
    /// <summary>2 = private (LM private list), 4 = public (LM's single public slot).</summary>
    public uint TagType { get; set; } = 2;
    /// <summary>1 = solo (shuffle), 2 = team, 3 = mix.</summary>
    public uint MatchingType { get; set; } = 1;
    public uint MemberLimit { get; set; }
    public string Start { get; set; } = "";
    public string End { get; set; } = "";
    public uint ClassIdMin { get; set; } = 1;
    public uint ClassIdMax { get; set; } = 4;
    public uint GradeIdMin { get; set; } = 1;
    public uint GradeIdMax { get; set; } = 11;
    public uint WinRateUpper { get; set; } = 100;
    public uint WinRateLower { get; set; }
    /// <summary>LM "unit setting rule" row (rule_type): 0 = off, 1 = on.</summary>
    public uint RuleType { get; set; }
    public uint FesRuleType { get; set; }
    /// <summary>Preset comment CUSTOM_MTCH_MSG_n (0 = none, 1-11).</summary>
    public uint Comment { get; set; }
    /// <summary>Advanced (cabinet side): battle timer override in seconds, 0 = normal.</summary>
    public uint Timer { get; set; }
    public bool RevengeFlag { get; set; }
    public bool RandomStageOnly { get; set; }
}

/// <summary>Join / leave / close by room code.</summary>
public class RoomCodeRequest : BasicCardRequest
{
    public string Code { get; set; } = "";
}
