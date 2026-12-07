namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-06 netcode active] What a Client reports, per card, about the cab that card is in: whether the game exe is the
/// original (<see cref="ExeOk"/>), whether the cab's hook turned its input-delay netcode on (<see cref="NetActive"/>; null = not
/// known, e.g. an older hook or Client) and the SHA-256 of the exe (<see cref="ExeKey"/>, hash only). Nothing here says who the player is.
/// </summary>
public readonly record struct NetcodeStatus(string? ExeKey, bool? ExeOk, bool? NetActive);

/// <summary>Why a card is refused (a plain code a Client can map to one line).</summary>
public enum NetcodeRefusal
{
    /// <summary>Not refused.</summary>
    None = 0,
    /// <summary>The cab's game exe isn't the original (<c>exe_not_original</c>).</summary>
    ExeNotOriginal,
    /// <summary>The hook's netcode didn't turn on in the cab (<c>netcode_off</c>).</summary>
    NetcodeOff,
    /// <summary>Strict mode only: the Client reported nothing about the cab (<c>not_reported</c>).</summary>
    NotReported,
}

/// <summary>
/// [2026-12-06 netcode active] Pure rules for refusing a card whose cab isn't running the netcode. A reported false is always
/// refused. A value that wasn't reported (null: older Client or hook, or no fresh presence) is allowed, unless
/// <c>NetcodeCheck.RequireNetcodeActive</c> is on: then both <c>exeOk</c> and <c>netActive</c> must be reported true.
/// </summary>
public static class NetcodeGate
{
    public const string ExeNotOriginalCode = "exe_not_original";
    public const string NetcodeOffCode = "netcode_off";
    public const string NotReportedCode = "not_reported";

    public static NetcodeRefusal Verdict(NetcodeStatus? s, bool strict)
    {
        if (s is { ExeOk: false }) return NetcodeRefusal.ExeNotOriginal;
        if (s is { NetActive: false }) return NetcodeRefusal.NetcodeOff;
        if (strict && (s is null || s.Value.ExeOk != true || s.Value.NetActive != true)) return NetcodeRefusal.NotReported;
        return NetcodeRefusal.None;
    }

    public static string Code(NetcodeRefusal r) => r switch
    {
        NetcodeRefusal.ExeNotOriginal => ExeNotOriginalCode,
        NetcodeRefusal.NetcodeOff => NetcodeOffCode,
        NetcodeRefusal.NotReported => NotReportedCode,
        _ => "ok",
    };

    /// <summary>One plain line for the player (a Client may show it as is). No addresses, no ids.</summary>
    public static string Message(NetcodeRefusal r) => r switch
    {
        NetcodeRefusal.ExeNotOriginal => "This game folder's exe isn't the original, so online play is off. Put the original exe back and start the game again.",
        NetcodeRefusal.NetcodeOff => "The netcode didn't turn on in this cab. Close the game and start it again.",
        NetcodeRefusal.NotReported => "This cab's netcode couldn't be checked. Update the Client, close the game and start it again.",
        _ => "",
    };

    /// <summary>The first (worst) refusal among several cards of one team. A refused card refuses its whole team.</summary>
    public static NetcodeRefusal Worst(IEnumerable<NetcodeRefusal> all)
    {
        var worst = NetcodeRefusal.None;
        foreach (var r in all)
            if (r != NetcodeRefusal.None && (worst == NetcodeRefusal.None || r < worst)) worst = r;
        return worst;
    }

    /// <summary>A hash the Client sends as <c>exeKey</c>: exactly 64 lower-case hex digits, else null.</summary>
    public static string? CleanKey(string? v)
    {
        if (v is null || v.Length != 64) return null;
        foreach (var c in v)
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return null;
        return v;
    }

    /// <summary>First 8 characters, for a log line when a room is disputed (never the whole hash).</summary>
    public static string Short(string? key) => key is { Length: >= 8 } ? key[..8] : "-";
}
