namespace ServerInfinite.Federation;

/// <summary>
/// [2026-11-23 result-fixes] When shared queues are on, a FillAfterSeconds at or below CrossServerAfterSeconds
/// seats CPU opponents before other servers get a chance to offer a human. Code defaults are already safe
/// (Fill 15, Cross 10); a live override of Fill=3 is what trips the warning.
/// </summary>
public static class FederationFillPolicy
{
    /// <summary>Seconds to add above CrossServerAfterSeconds when Fill would otherwise fire first.</summary>
    public const double MarginSeconds = 5;

    /// <summary>
    /// The FillAfter to use on the matchmaker. <paramref name="raised"/> is true when the value was increased so
    /// cross-server humans are preferred over a CPU fill.
    /// </summary>
    public static double PreferCrossServerHumans(double fillAfter, bool sharedQueues, double crossAfter, out bool raised)
    {
        if (sharedQueues && crossAfter >= fillAfter)
        {
            raised = true;
            return crossAfter + MarginSeconds;
        }
        raised = false;
        return fillAfter;
    }
}
