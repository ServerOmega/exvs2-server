namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-06 netcode active] What a Client reports, per card, about the cab that card is in: whether the game exe is the
/// original (<see cref="ExeOk"/>), whether the cab's hook turned its input-delay netcode on (<see cref="NetActive"/>; null = not
/// known, e.g. an older hook or Client) and the SHA-256 of the exe (<see cref="ExeKey"/>, hash only). Nothing here says who the player is.
/// [2026-12-10 file checks] <see cref="HookOk"/> (the cab's hook DLL is on the Client's approved list) and <see cref="ReaderOk"/> (its
/// bngrw.dll is a supported one) work like <see cref="ExeOk"/>; null = not known (an older Client).
/// </summary>
public readonly record struct NetcodeStatus(string? ExeKey, bool? ExeOk, bool? NetActive, bool? HookOk = null, bool? ReaderOk = null,
    string? ClientVersion = null);

/// <summary>Why a card is refused (a plain code a Client can map to one line).</summary>
public enum NetcodeRefusal
{
    /// <summary>Not refused.</summary>
    None = 0,
    /// <summary>The cab's game exe isn't the original (<c>exe_not_original</c>).</summary>
    ExeNotOriginal,
    /// <summary>[2026-12-10] The cab's hook DLL isn't on the approved list (<c>hook_not_approved</c>).</summary>
    HookNotApproved,
    /// <summary>[2026-12-10] The cab's bngrw.dll isn't a supported one (<c>reader_not_supported</c>).</summary>
    ReaderNotSupported,
    /// <summary>The hook's netcode didn't turn on in the cab (<c>netcode_off</c>).</summary>
    NetcodeOff,
    /// <summary>Strict mode only: the Client reported nothing about the cab (<c>not_reported</c>).</summary>
    NotReported,
    /// <summary>[2026-12-13] The Client is older than <c>NetcodeCheck.MinClientVersion</c> (<c>client_outdated</c>).</summary>
    ClientOutdated,
}

/// <summary>
/// [2026-12-06 netcode active] Pure rules for refusing a card whose cab isn't running the netcode. A reported false is always
/// refused, for the exe, the hook DLL and bngrw.dll alike. A value that wasn't reported (null: older Client or hook, or no fresh
/// presence) is allowed, unless <c>NetcodeCheck.RequireNetcodeActive</c> is on: then both <c>exeOk</c> and <c>netActive</c> must be
/// reported true; and unless <c>NetcodeCheck.RequireFileChecks</c> is on: then <c>hookOk</c> and <c>readerOk</c> must be reported true too.
/// </summary>
public static class NetcodeGate
{
    public const string ExeNotOriginalCode = "exe_not_original";
    public const string HookNotApprovedCode = "hook_not_approved";
    public const string ReaderNotSupportedCode = "reader_not_supported";
    public const string NetcodeOffCode = "netcode_off";
    public const string NotReportedCode = "not_reported";
    public const string ClientOutdatedCode = "client_outdated";

    /// <param name="minClientVersion">[2026-12-13] NetcodeCheck.MinClientVersion ("" or null = no minimum).</param>
    public static NetcodeRefusal Verdict(NetcodeStatus? s, bool strict, bool strictFiles = false, string? minClientVersion = null)
    {
        if (s is { ExeOk: false }) return NetcodeRefusal.ExeNotOriginal;
        // an old Client's own file checks come from an old approved list, so tell it to update before anything else
        if (s is { } sv && ClientVersionGate.IsBelow(sv.ClientVersion, minClientVersion)) return NetcodeRefusal.ClientOutdated;
        if (s is { HookOk: false }) return NetcodeRefusal.HookNotApproved;
        if (s is { ReaderOk: false }) return NetcodeRefusal.ReaderNotSupported;
        if (s is { NetActive: false }) return NetcodeRefusal.NetcodeOff;
        if (strict && (s is null || s.Value.ExeOk != true || s.Value.NetActive != true)) return NetcodeRefusal.NotReported;
        if (strictFiles && (s is null || s.Value.HookOk != true || s.Value.ReaderOk != true)) return NetcodeRefusal.NotReported;
        return NetcodeRefusal.None;
    }

    public static string Code(NetcodeRefusal r) => r switch
    {
        NetcodeRefusal.ExeNotOriginal => ExeNotOriginalCode,
        NetcodeRefusal.HookNotApproved => HookNotApprovedCode,
        NetcodeRefusal.ReaderNotSupported => ReaderNotSupportedCode,
        NetcodeRefusal.NetcodeOff => NetcodeOffCode,
        NetcodeRefusal.NotReported => NotReportedCode,
        NetcodeRefusal.ClientOutdated => ClientOutdatedCode,
        _ => "ok",
    };

    /// <summary>One plain line for the player (a Client may show it as is). No addresses, no ids.</summary>
    public static string Message(NetcodeRefusal r) => r switch
    {
        NetcodeRefusal.ExeNotOriginal => "This game folder's exe isn't the original, so online play is off. Put the original exe back and start the game again.",
        NetcodeRefusal.HookNotApproved => "This game folder's hook file isn't an approved one, so online play is off. Put the approved hook back and start the game again.",
        NetcodeRefusal.ReaderNotSupported => "This game folder's bngrw.dll isn't a supported one, so online play is off. Put a supported bngrw.dll in the folder and start the game again.",
        NetcodeRefusal.NetcodeOff => "The netcode didn't turn on in this cab. Close the game and start it again.",
        NetcodeRefusal.NotReported => "This cab's netcode couldn't be checked. Update the Client, close the game and start it again.",
        NetcodeRefusal.ClientOutdated => "Your EXVS2 Client is out of date, so online play is off. Update the Client, then start the game again.",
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
