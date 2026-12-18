namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-17 maintenance] Drain mode: while on, no new matchmaking search starts (the entry gets the same
/// ERR_MAINTENANCE answer a banned player gets), so running battles can finish before a restart or update.
/// One volatile read per entry; nothing else on the match path changes.
/// </summary>
public static class MaintenanceGate
{
    private static volatile bool _draining;
    private static volatile string _message = "";

    public static bool Draining => _draining;
    public static string Message => _message;

    public static void Set(bool draining, string? message = null)
    {
        _message = draining ? (message ?? "") : "";
        _draining = draining;
    }
}
