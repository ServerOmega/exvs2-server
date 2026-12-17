namespace WebUIInfinite.Shared.Dto.Request;

public class OperatorUpdateRunRequest
{
    /// <summary>The operator already saw the warning that players or matches are active.</summary>
    public bool ConfirmBusy { get; set; }
}

public class OperatorUpdateEnabledRequest
{
    public bool Enabled { get; set; }
}
