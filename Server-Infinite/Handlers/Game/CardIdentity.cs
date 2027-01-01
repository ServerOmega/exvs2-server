namespace ServerInfinite.Handlers.Game;

/// <summary>Access-code and chip-id shape used when a cabinet creates or looks up a card.</summary>
public static class CardIdentity
{
    public const int MaxLen = 32;

    public static bool Ok(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLen) return false;
        foreach (var c in value)
            if (!char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_') return false;
        return true;
    }
}
