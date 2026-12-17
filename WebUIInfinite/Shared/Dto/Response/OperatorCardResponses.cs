namespace WebUIInfinite.Shared.Dto.Response;

/// <summary>One row on the operator card list. The access code is only its last four characters.</summary>
public class OperatorCardRowDto
{
    public int PilotId { get; set; }
    public string Name { get; set; } = "";
    public string AccessTail { get; set; } = "";
    public bool Locked { get; set; }
}

public class OperatorCardPageDto
{
    public List<OperatorCardRowDto> Cards { get; set; } = new();
    public int Page { get; set; }
    public bool More { get; set; }
}

/// <summary>One card the operator may view. The access code is included because this page can search by it.</summary>
public class OperatorCardDetailDto
{
    public int PilotId { get; set; }
    public string Name { get; set; } = "";
    public string AccessCode { get; set; } = "";
    public bool Locked { get; set; }
    public bool FixPositionRadar { get; set; }
    public bool EnableQuickStart { get; set; }
    public int MarkerColorId { get; set; }
    /// <summary>Favourite mobile suit ids, at most six.</summary>
    public List<uint> FavouriteSuits { get; set; } = new();
}

public class OperatorCardSaveDto
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public OperatorCardDetailDto? Card { get; set; }
}
