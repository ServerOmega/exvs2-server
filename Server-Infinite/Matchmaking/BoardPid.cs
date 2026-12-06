using System.Security.Cryptography;
using System.Text;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [exvs2-lobbies 2026-12-06 combined board] The id a matchmaker gives a player when it sends its boards to a master for
/// the combined board: "p1-" plus 24 hex digits of SHA-256("exvs2-combined-v1:" + the card's board key). The board key
/// itself (HMAC of the card's secret) is never sent, and the id can't be turned back into it, a card id, a pilot id or an
/// access code. The same card gets the same id on every server, which is how one player becomes one row. It is only
/// ever sent to a master over the signed feed and is stripped from the combined board the master publishes.
/// </summary>
public static class BoardPid
{
    public const string Prefix = "p1-";

    public static string Of(string boardKey)
    {
        var h = SHA256.HashData(Encoding.UTF8.GetBytes("exvs2-combined-v1:" + boardKey));
        return Prefix + Convert.ToHexString(h, 0, 12).ToLowerInvariant();
    }

    public static bool IsValid(string? pid)
    {
        if (pid is not { Length: 27 } || !pid.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        for (var i = Prefix.Length; i < pid.Length; i++)
            if (!(pid[i] is >= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }
}
