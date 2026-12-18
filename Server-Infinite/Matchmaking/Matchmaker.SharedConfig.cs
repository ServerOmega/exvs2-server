namespace ServerInfinite.Matchmaking;

public sealed partial class Matchmaker
{
    /// <summary>Executes <paramref name="apply"/> while holding the matchmaker lock so live config updates are atomic.</summary>
    public void UpdateConfigLocked(Action<Matchmaker> apply)
    {
        lock (_gate) apply(this);
    }
}
