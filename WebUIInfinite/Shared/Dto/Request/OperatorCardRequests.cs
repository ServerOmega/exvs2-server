namespace WebUIInfinite.Shared.Dto.Request;

/// <summary>Fields an operator may change on a card. Identity (access code, chip) is not in here.</summary>
public class OperatorCardEditRequest
{
    public string Name { get; set; } = "";
    public bool Locked { get; set; }
    public bool FixPositionRadar { get; set; }
    public bool EnableQuickStart { get; set; }
    public int MarkerColorId { get; set; }
    public List<uint> FavouriteSuits { get; set; } = new();
}

public class OperatorCardLockRequest
{
    public bool Locked { get; set; }
}

public class OperatorCardDeleteRequest
{
    public bool Confirm { get; set; }
}

/// <summary>The same shape the export download uses. Pilot id picks the card. Access code is not applied.</summary>
public class OperatorCardImportRequest
{
    public int PilotId { get; set; }
    public string Name { get; set; } = "";
    public bool Locked { get; set; }
    public bool FixPositionRadar { get; set; }
    public bool EnableQuickStart { get; set; }
    public int MarkerColorId { get; set; }
    public List<uint> FavouriteSuits { get; set; } = new();
}
