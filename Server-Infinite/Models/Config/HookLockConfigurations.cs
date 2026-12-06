namespace ServerInfinite.Models.Config;

/// <summary>
/// [2026-12-05 hook lock] Only put players whose cabs run the exact same hook DLL build in one room (ONLINE_MATCHMAKING.md "Hook lock").
/// Each Client reports a hook key in its presence report: <c>hookKey</c> (the SHA-256 of the hook DLL at the cab this card is in, newer
/// Clients) or, from older Clients, <c>hookSha256</c> (every official hook in that Client's game folders, comma-separated). Players whose
/// Client reported no key share one "unknown" pool: they meet each other but never a player with a key. Off by default.
/// </summary>
public class HookLockConfigurations
{
    /// <summary>Apply the rule when forming rooms (every mode). false = hook builds are not compared.</summary>
    public bool Enabled { get; set; } = false;
}
