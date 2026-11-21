namespace ServerInfinite.LmRelay;

/// <summary>[exvs2-lobbies 2026-11-18] Masks another home's relay name: "home-a" -> "ho•••a". Same rule as the
/// launcher's seat map (Exvs2Launcher.Core.Relay.NameMask), so both show the same text.</summary>
public static class NameMask
{
    public const char Dot = '\u2022';

    public static string Mask(string? name)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0) return "someone";
        if (n.Length <= 3) return n[0] + new string(Dot, 2);
        if (n.Length <= 5) return n[..2] + new string(Dot, 3);
        return n[..2] + new string(Dot, 3) + n[^1];
    }

    /// <summary>Relay names the hub and the launcher accept: 1-32 of A-Z a-z 0-9 - _ .</summary>
    public static bool IsValidRelayName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 32) return false;
        foreach (var c in name)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) return false;
        return true;
    }

    /// <summary>LM ids as the hub accepts them (LmDefinition.ValidId): 1-32 of a-z 0-9 - _ .</summary>
    public static bool IsValidLmId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 32 && id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_');
}
