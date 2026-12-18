using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-11-22 profiles] Optional profile summary a card server sends on presence (POST /tag/presence "profile") when the
/// player turned "Share my profile with other players" on. Numbers, master ids and one short title text only: never a
/// card id, pilot id, access code, serial or address. <see cref="Key"/> is an opaque per-card hash made by the card
/// server just for profiles (not the leaderboard key), so it can't be joined to anything else.
/// Older card servers never send it; unknown fields are ignored.
/// </summary>
public sealed class ProfileSummaryIn
{
    public string? Key { get; set; }
    public int? Level { get; set; }
    public int? Prestige { get; set; }
    public ProfileClassIn? ClassSolo { get; set; }
    public ProfileClassIn? ClassTeam { get; set; }
    /// <summary>The card's favorite suits (master ids, in slot order).</summary>
    public List<long>? Favorites { get; set; }
    /// <summary>Most used suits with how many battles each.</summary>
    public List<ProfileSuitIn>? TopSuits { get; set; }
    public List<ProfileModeIn>? Modes { get; set; }
    public string? Title { get; set; }
    public long? TitleId { get; set; }
    public long? GaugeId { get; set; }
    public List<ProfileResultIn>? Recent { get; set; }
    /// <summary>[2026-12-08 profile] Current win/loss run, class rate history and most frequent teammate (all optional).</summary>
    public ProfileStreakIn? Streak { get; set; }
    public ProfileRatesIn? RateHistory { get; set; }
    public ProfilePartnerIn? Partner { get; set; }
}

public sealed class ProfileStreakIn
{
    public bool Win { get; set; }
    public long Count { get; set; }
}

public sealed class ProfileRatesIn
{
    public List<double>? Solo { get; set; }
    public List<double>? Team { get; set; }
}

/// <summary>A player named in a shared match or as a partner: display name, suit and the other player's opaque profile key. Never an id or address.</summary>
public sealed class ProfilePlayerIn
{
    public string? Name { get; set; }
    public long SuitId { get; set; }
    public bool Cpu { get; set; }
    public string? Key { get; set; }
}

public sealed class ProfilePartnerIn
{
    public string? Name { get; set; }
    public string? Key { get; set; }
    public long Matches { get; set; }
    public long Wins { get; set; }
}

public sealed class ProfileClassIn
{
    public long ClassId { get; set; }
    public long Grade { get; set; }
    public double Rate { get; set; }
}

public sealed class ProfileSuitIn
{
    public long Id { get; set; }
    public long Uses { get; set; }
    /// <summary>[2026-12-08 profile] Optional; kept only when wins + losses equal the battles.</summary>
    public long? Wins { get; set; }
    public long? Losses { get; set; }
}

public sealed class ProfileModeIn
{
    public string? Mode { get; set; }
    public long Wins { get; set; }
    public long Losses { get; set; }
}

public sealed class ProfileResultIn
{
    public string? Mode { get; set; }
    public bool Win { get; set; }
    public long SuitId { get; set; }
    /// <summary>[2026-12-08 profile] When it was played (unix seconds) and who played it; all optional.</summary>
    public long? At { get; set; }
    public ProfilePlayerIn? Mate { get; set; }
    public List<ProfilePlayerIn>? Foes { get; set; }
}

/// <summary>
/// [2026-11-22 profiles] Shared player profiles, keyed by the opaque profile key. A profile lives while its card's
/// presence is fresh and for <see cref="KeepAfterSeconds"/> after (so a name in a just-finished match can still be
/// opened); it is dropped at once when the player turns sharing off. Inputs are validated and size-bounded; anything
/// out of range is dropped, never clamped into a wrong id. Thread-safe, memory only (nothing is written to disk).
/// </summary>
public sealed class PlayerProfileStore
{
    public const int MaxProfiles = 4096;
    public const int MaxFavorites = 5;
    public const int MaxTopSuits = 8;
    public const int MaxModes = 10;
    public const int MaxRecent = 10;
    public const int MaxFoes = 3;
    public const int MaxRates = 20;
    public const int MaxTitleChars = 40;
    public const long MaxCount = 10_000_000;
    public const double KeepAfterSeconds = 6 * 3600;
    /// <summary>[2026-11-22 bug hunt] How long a profile key stays with its pilot after that pilot's last report.</summary>
    public const double ClaimSeconds = 180;
    /// <summary>Modes a profile may show win rates for (anything else is dropped).</summary>
    public static readonly string[] ModeNames = { "class-solo", "class-team", "free", "fes", "shuffle", "private", "online", "tournament", "offline", "cpu" };

    private static readonly Regex KeyFormat = new("^[0-9a-f]{32}$", RegexOptions.CultureInvariant);

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _byKey = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, string> _keyOf = new();

    private sealed class Entry { public JsonObject Profile = new(); public double At; public uint Pilot; }

    public int Count { get { lock (_gate) return _byKey.Count; } }

    /// <summary>Reports that tried to use a profile key another live pilot holds (ignored).</summary>
    public long RefusedTakeovers { get; private set; }

    public static string? CleanKey(string? key)
    {
        var k = (key ?? "").Trim().ToLowerInvariant();
        return KeyFormat.IsMatch(k) ? k : null;
    }

    /// <summary>
    /// Apply a presence report: a valid profile stores it; a report without a profile (a heartbeat) leaves things as
    /// they are. [2026-12-08] The share flag is ignored (the Client's "Share my profile with other players" switch is
    /// retired): an older Client that sends share == false no longer drops a stored profile. The hidden flag is ignored
    /// too (the Client hide switch is retired). A profile with a malformed key is still dropped.
    /// </summary>
    public void Apply(uint pilotId, bool hidden, bool? share, ProfileSummaryIn? profile, double now)
    {
        _ = hidden;
        _ = share;
        if (pilotId == 0) return;
        if (profile is null) { Touch(pilotId, now); return; }
        var key = CleanKey(profile.Key);
        if (key is null) { Drop(pilotId); return; }
        var clean = Clean(profile, key);
        lock (_gate)
        {
            if (_keyOf.TryGetValue(pilotId, out var old) && old != key) { _byKey.Remove(old); _keyOf.Remove(pilotId); }
            if (_byKey.TryGetValue(key, out var prev) && prev.Pilot != pilotId)
            {
                // [2026-11-22 bug hunt] profile keys are public (player rows, seats), so a key still in use by another
                // pilot can't be taken over: that would let any card server overwrite someone else's shared profile.
                // A card that really moved (another card server = another pilot id) gets it once the old pilot has
                // been quiet for ClaimSeconds.
                if (now - prev.At < ClaimSeconds) { RefusedTakeovers++; return; }
                _keyOf.Remove(prev.Pilot);   // the old pilot went quiet: the key moves
            }
            _byKey[key] = new Entry { Profile = clean, At = now, Pilot = pilotId };
            _keyOf[pilotId] = key;
            Trim(now);
        }
    }

    /// <summary>Keep a sharing pilot's profile alive on a heartbeat that didn't resend it.</summary>
    public void Touch(uint pilotId, double now)
    {
        lock (_gate)
            if (_keyOf.TryGetValue(pilotId, out var k) && _byKey.TryGetValue(k, out var e)) e.At = now;
    }

    /// <summary>Forget this pilot's profile now (a report carried a malformed profile key).</summary>
    public void Drop(uint pilotId)
    {
        lock (_gate)
        {
            if (!_keyOf.Remove(pilotId, out var k)) return;
            if (_byKey.TryGetValue(k, out var e) && e.Pilot == pilotId) _byKey.Remove(k);
        }
    }

    /// <summary>Profile key a sharing pilot publishes on player rows / seats (null = not sharing).</summary>
    public string? KeyOf(uint pilotId, double now)
    {
        lock (_gate)
            return _keyOf.TryGetValue(pilotId, out var k) && _byKey.TryGetValue(k, out var e) && now - e.At <= KeepAfterSeconds ? k : null;
    }

    /// <summary>[2026-12-17 friend id] The wire pilot id (Friend ID) of the pilot that stored this profile key (0 = unknown or
    /// expired). One dictionary lookup under the store lock; no database.</summary>
    public uint PilotOf(string? key, double now)
    {
        var k = CleanKey(key);
        if (k is null) return 0;
        lock (_gate)
            return _byKey.TryGetValue(k, out var e) && now - e.At <= KeepAfterSeconds ? e.Pilot : 0;
    }

    /// <summary>[2026-12-16 player list level] The level in a pilot's stored profile summary (0 = none stored).
    /// The profile viewer reads this same summary, so the player list can show the same level without another request.</summary>
    public uint LevelOf(uint pilotId, double now)
    {
        if (pilotId == 0) return 0;
        lock (_gate)
        {
            if (!_keyOf.TryGetValue(pilotId, out var k) || !_byKey.TryGetValue(k, out var e) || e.Pilot != pilotId) return 0;
            if (now - e.At > KeepAfterSeconds) return 0;
            return e.Profile["level"] is JsonValue v && v.TryGetValue<int>(out var lv) && lv is > 0 and <= 9999 ? (uint)lv : 0;
        }
    }

    /// <summary>A copy of the stored profile (null = unknown, opted out or expired).</summary>
    public JsonObject? Get(string? key, double now)
    {
        var k = CleanKey(key);
        if (k is null) return null;
        lock (_gate)
        {
            if (!_byKey.TryGetValue(k, out var e)) return null;
            if (now - e.At > KeepAfterSeconds) { _byKey.Remove(k); _keyOf.Remove(e.Pilot); return null; }
            return (JsonObject)e.Profile.DeepClone();
        }
    }

    private void Trim(double now)
    {
        if (_byKey.Count <= MaxProfiles) return;
        foreach (var kv in _byKey.Where(kv => now - kv.Value.At > KeepAfterSeconds).ToList()) { _byKey.Remove(kv.Key); _keyOf.Remove(kv.Value.Pilot); }
        foreach (var kv in _byKey.OrderBy(kv => kv.Value.At).Take(Math.Max(0, _byKey.Count - MaxProfiles)).ToList()) { _byKey.Remove(kv.Key); _keyOf.Remove(kv.Value.Pilot); }
    }

    private static JsonObject? PlayerItem(ProfilePlayerIn? x)
    {
        if (x is null) return null;
        var name = CleanText(x.Name);
        var o = new JsonObject { ["name"] = name, ["suitId"] = PresenceFlair.MsId(x.SuitId) };
        if (x.Cpu) o["cpu"] = true;
        if (!x.Cpu && CleanKey(x.Key) is { } k) o["key"] = k;
        return x.Cpu || name.Length > 0 || o["suitId"]!.GetValue<long>() > 0 ? o : null;
    }

    private static JsonObject RecentItem(ProfileResultIn r, DateTimeOffset now)
    {
        var o = new JsonObject { ["mode"] = CleanMode(r.Mode), ["win"] = r.Win, ["suitId"] = PresenceFlair.MsId(r.SuitId) };
        // a time in the future (more than an hour ahead) or before 2000 is dropped, never corrected
        if (r.At is long at && at >= 946_684_800 && at <= now.ToUnixTimeSeconds() + 3600) o["at"] = at;
        if (PlayerItem(r.Mate) is { } m) o["mate"] = m;
        var foes = (r.Foes ?? new()).Select(PlayerItem).Where(f => f is not null).Take(MaxFoes).Select(f => (JsonNode)f!).ToArray();
        if (foes.Length > 0) o["foes"] = new JsonArray(foes);
        return o;
    }

    /// <summary>A class rate history: finite numbers in range, the latest <see cref="MaxRates"/>, and only when there are at least three (fewer is no history).</summary>
    private static List<double> Rates(List<double>? pts)
    {
        var ok = (pts ?? new()).Where(d => double.IsFinite(d) && d is >= 0 and <= 100_000).Select(d => Math.Round(d, 2)).TakeLast(MaxRates).ToList();
        return ok.Count >= 3 ? ok : new List<double>();
    }

    private static long Count0(long v) => v is >= 0 and <= MaxCount ? v : 0;

    public static string? CleanMode(string? m)
    {
        var v = (m ?? "").Trim().ToLowerInvariant();
        return ModeNames.Contains(v) ? v : null;
    }

    /// <summary>Printable text only, no control / format characters, at most <see cref="MaxTitleChars"/> characters.</summary>
    public static string CleanText(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var sb = new System.Text.StringBuilder();
        var n = 0;
        var e = StringInfo.GetTextElementEnumerator(s.Trim());
        while (e.MoveNext() && n < MaxTitleChars)
        {
            var t = e.GetTextElement();
            if (t.Any(c => char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)) continue;
            sb.Append(t);
            n++;
        }
        return sb.ToString().Trim();
    }

    private static JsonObject? Class(ProfileClassIn? c)
    {
        if (c is null) return null;
        var id = PresenceFlair.ClassId(c.ClassId);
        if (id == 0) return null;
        var rate = double.IsFinite(c.Rate) && c.Rate is >= 0 and <= 100_000 ? Math.Round(c.Rate, 2) : 0;
        return new JsonObject { ["classId"] = id, ["grade"] = PresenceFlair.Grade(c.Grade), ["rate"] = rate };
    }

    /// <summary>The stored (and served) form. Only fields that passed validation; all others are left out.</summary>
    public static JsonObject Clean(ProfileSummaryIn p, string key) => Clean(p, key, DateTimeOffset.UtcNow);

    public static JsonObject Clean(ProfileSummaryIn p, string key, DateTimeOffset nowUtc)
    {
        var now = nowUtc;
        var o = new JsonObject { ["key"] = key };
        if (p.Level is int lv && lv is > 0 and <= 9999) o["level"] = lv;
        if (p.Prestige is int pr && pr is > 0 and <= 99) o["prestige"] = pr;
        if (Class(p.ClassSolo) is { } cs) o["classSolo"] = cs;
        if (Class(p.ClassTeam) is { } ct) o["classTeam"] = ct;
        var fav = (p.Favorites ?? new()).Select(PresenceFlair.MsId).Where(x => x > 0).Distinct().Take(MaxFavorites).ToList();
        if (fav.Count > 0) o["favorites"] = new JsonArray(fav.Select(x => (JsonNode)x).ToArray());
        var top = (p.TopSuits ?? new()).Where(s => s is not null).Select(s => (Id: PresenceFlair.MsId(s.Id), Uses: Count0(s.Uses)))
            .Where(s => s.Id > 0 && s.Uses > 0).GroupBy(s => s.Id).Select(g => g.First()).Take(MaxTopSuits).ToList();
        if (top.Count > 0)
        {
            var raw = (p.TopSuits ?? new()).Where(s => s is not null).ToList();
            o["topSuits"] = new JsonArray(top.Select(s =>
            {
                var item = new JsonObject { ["id"] = s.Id, ["uses"] = s.Uses };
                // wins and losses are optional (older card servers don't send them) and must add up to the battles
                var src = raw.FirstOrDefault(r => PresenceFlair.MsId(r.Id) == s.Id);
                if (src?.Wins is long w && src.Losses is long l && Count0(w) + Count0(l) == s.Uses) { item["wins"] = Count0(w); item["losses"] = Count0(l); }
                return (JsonNode)item;
            }).ToArray());
        }
        var modes = (p.Modes ?? new()).Where(m => m is not null).Select(m => (Mode: CleanMode(m.Mode), W: Count0(m.Wins), L: Count0(m.Losses)))
            .Where(m => m.Mode is not null && m.W + m.L > 0).GroupBy(m => m.Mode).Select(g => g.First()).Take(MaxModes).ToList();
        if (modes.Count > 0) o["modes"] = new JsonArray(modes.Select(m => (JsonNode)new JsonObject { ["mode"] = m.Mode, ["wins"] = m.W, ["losses"] = m.L }).ToArray());
        if (CleanText(p.Title) is { Length: > 0 } title) o["title"] = title;
        if (p.TitleId is long ti && ti is > 0 and <= PresenceFlair.MaxMsId) o["titleId"] = ti;
        if (p.GaugeId is long gi && gi is > 0 and <= PresenceFlair.MaxMsId) o["gaugeId"] = gi;
        var recent = (p.Recent ?? new()).Where(r => r is not null && CleanMode(r.Mode) is not null).Take(MaxRecent)
            .Select(r => (JsonNode)RecentItem(r, now)).ToArray();
        if (recent.Length > 0) o["recent"] = new JsonArray(recent);
        if (p.Streak is { } st && st.Count is > 0 and <= 100_000) o["streak"] = new JsonObject { ["win"] = st.Win, ["count"] = st.Count };
        var solo = Rates(p.RateHistory?.Solo);
        var team = Rates(p.RateHistory?.Team);
        if (solo.Count > 0 || team.Count > 0)
            o["rateHistory"] = new JsonObject
            {
                ["solo"] = new JsonArray(solo.Select(x => (JsonNode)x).ToArray()),
                ["team"] = new JsonArray(team.Select(x => (JsonNode)x).ToArray()),
            };
        if (p.Partner is { } pt && CleanText(pt.Name) is { Length: > 0 } pn && pt.Matches is > 0 and <= 100_000)
        {
            var partner = new JsonObject { ["name"] = pn, ["matches"] = pt.Matches, ["wins"] = Math.Clamp(pt.Wins, 0, pt.Matches) };
            if (CleanKey(pt.Key) is { } pk) partner["key"] = pk;
            o["partner"] = partner;
        }
        return o;
    }

    /// <summary>Re-validate a profile that came from a federation peer (same rules as a card server's).</summary>
    public static JsonObject? FromPeer(JsonNode? n, string key)
    {
        if (n is not JsonObject o || CleanKey((string?)o["key"]) != key) return null;
        try
        {
            var p = System.Text.Json.JsonSerializer.Deserialize<ProfileSummaryIn>(o.ToJsonString(), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { MaxDepth = 8 });
            return p is null ? null : Clean(p, key);
        }
        catch (System.Text.Json.JsonException) { return null; }
    }
}
