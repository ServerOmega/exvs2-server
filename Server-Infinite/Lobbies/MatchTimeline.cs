using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ServerInfinite.Lobbies;

/// <summary>One parsed structured event (schema v1).</summary>
public sealed class TimelineEvent
{
    public DateTimeOffset Ts { get; init; }
    public string Src { get; init; } = "";
    public string Ev { get; init; } = "";
    public string? Match { get; init; }
    public ulong Room { get; init; }
    public string? Cab { get; init; }
    public uint Apply { get; init; }
    public uint Node { get; init; }
    public IReadOnlyList<string> Cabs { get; init; } = Array.Empty<string>();
    public IReadOnlyDictionary<string, string> Fields { get; init; } = new Dictionary<string, string>();

    public string? Field(string k) => Fields.TryGetValue(k, out var v) ? v : null;

    private static readonly HashSet<string> Core = new() { "v", "ts", "src", "ev", "match", "room", "cab", "apply", "node", "cabs" };

    public static TimelineEvent? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || line[0] != '{') return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            if (!r.TryGetProperty("ev", out var ev) || !r.TryGetProperty("ts", out var ts)) return null;
            if (!DateTimeOffset.TryParse(ts.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) return null;
            var fields = new Dictionary<string, string>();
            var cabs = new List<string>();
            foreach (var p in r.EnumerateObject())
            {
                if (p.Name == "cabs" && p.Value.ValueKind == JsonValueKind.Array)
                    cabs.AddRange(p.Value.EnumerateArray().Select(x => x.ToString()));
                if (Core.Contains(p.Name)) continue;
                fields[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.GetRawText();
            }
            return new TimelineEvent
            {
                Ts = at,
                Src = Str(r, "src") ?? "",
                Ev = ev.GetString() ?? "",
                Match = Str(r, "match"),
                Room = r.TryGetProperty("room", out var room) && room.TryGetUInt64(out var rv) ? rv : 0,
                Cab = Str(r, "cab"),
                Apply = r.TryGetProperty("apply", out var a) && a.TryGetUInt32(out var av) ? av : 0,
                Node = r.TryGetProperty("node", out var n) && n.TryGetUInt32(out var nv) ? nv : 0,
                Cabs = cabs,
                Fields = fields,
            };
        }
        catch (Exception) { return null; }
    }

    private static string? Str(JsonElement r, string k) =>
        r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

public sealed record TimelineEntry(DateTimeOffset Ts, string Cab, string Src, string Ev, string Detail, double? SincePrev);
public sealed record TimelineGap(string Cab, string Stage, string From, string To, double Seconds, double Limit);
public sealed record MatchSummary(string MatchId, DateTimeOffset At, ulong Room, string World, int Humans, int Seats);

public sealed class MatchTimelineResult
{
    public string MatchId { get; init; } = "";
    public ulong Room { get; init; }
    public string World { get; init; } = "";
    public DateTimeOffset? CreatedAt { get; init; }
    public List<string> Cabs { get; } = new();
    public List<TimelineEntry> Entries { get; } = new();
    public List<TimelineGap> Gaps { get; } = new();
    public bool Found => Entries.Count > 0;
}

/// <summary>
/// [exvs2-lobbies 2026-11-17] Rebuilds the stage timeline of one match from structured event lines (matchmaker and
/// card-server files can be mixed). Joins: same <c>match</c>; or a card event with the room id and one of the room's
/// cabs; or (cab, apply_id) as logged by the matchmaker's match_found; or, for card events with neither, the cab's
/// events between this room and its next one. Stage gaps over <see cref="GapThresholds"/> are listed.
/// </summary>
public static class MatchTimeline
{
    private static readonly string[] CabStages =
    {
        EventNames.CardInsert, EventNames.QueueStart, EventNames.QueueStop, EventNames.MatchFound, EventNames.LoadStart,
        EventNames.PeerConnect, EventNames.LoadEnd, EventNames.BattleStart, EventNames.ResultSaved, EventNames.Disconnect,
        EventNames.RoomEnded, EventNames.GapWarning,
    };

    public static List<TimelineEvent> ParseLines(IEnumerable<string> lines) =>
        lines.Select(TimelineEvent.Parse).OfType<TimelineEvent>().OrderBy(e => e.Ts).ToList();

    public static IEnumerable<string> ReadFiles(IEnumerable<string> paths)
    {
        foreach (var p in paths)
        {
            IEnumerable<string> lines;
            try
            {
                using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs);
                lines = sr.ReadToEnd().Split('\n');
            }
            catch (Exception) { continue; }
            foreach (var l in lines) yield return l.TrimEnd('\r');
        }
    }

    /// <summary>Matches seen in the events, newest first.</summary>
    public static List<MatchSummary> ListMatches(IReadOnlyList<TimelineEvent> events)
    {
        var list = new Dictionary<string, MatchSummary>();
        foreach (var e in events)
        {
            if (e.Match == null) continue;
            if (e.Ev == EventNames.RoomCreated)
                list[e.Match] = new MatchSummary(e.Match, e.Ts, e.Room, e.Field("world") ?? "", Int(e.Field("humans")), Int(e.Field("seats")));
            else if (!list.ContainsKey(e.Match))
                list[e.Match] = new MatchSummary(e.Match, e.Ts, e.Room, e.Field("world") ?? e.Field("mode") ?? "", 0, 0);
        }
        return list.Values.OrderByDescending(m => m.At).ToList();
    }

    public static ulong RoomOf(string matchId)
    {
        var i = matchId.LastIndexOf('-');
        return i > 0 && ulong.TryParse(matchId[(i + 1)..], out var r) ? r : 0;
    }

    public static MatchTimelineResult Build(IReadOnlyList<TimelineEvent> events, string matchId, GapThresholds? gaps = null)
    {
        gaps ??= new GapThresholds();
        var anchor = events.FirstOrDefault(e => e.Ev == EventNames.RoomCreated && e.Match == matchId);
        var room = anchor?.Room ?? RoomOf(matchId);
        var direct = events.Where(e => e.Match == matchId).ToList();
        var t0 = anchor?.Ts ?? direct.Select(e => e.Ts).DefaultIfEmpty().Min();
        var result = new MatchTimelineResult
        {
            MatchId = matchId, Room = room, World = anchor?.Field("world") ?? direct.Select(e => e.Field("world") ?? e.Field("mode")).FirstOrDefault(x => x != null) ?? "",
            CreatedAt = anchor?.Ts,
        };
        if (direct.Count == 0) return result;

        var cabs = new List<string>();
        if (anchor != null) cabs.AddRange(anchor.Cabs.Where(c => c != "-"));
        foreach (var e in direct) if (e.Cab != null && !cabs.Contains(e.Cab)) cabs.Add(e.Cab);
        result.Cabs.AddRange(cabs);

        // the cab's apply id as the matchmaker saw it (match_found) or, without matchmaker events, as the card server
        // logged it with the result: joins the card events logged before the room id was known
        var applyByCab = direct.Where(e => e.Ev == EventNames.MatchFound && e.Cab != null && e.Apply != 0)
            .GroupBy(e => e.Cab!).ToDictionary(g => g.Key, g => g.First().Apply);
        if (anchor == null)
            foreach (var g in direct.Where(e => e.Cab != null && e.Apply != 0).GroupBy(e => e.Cab!))
                applyByCab.TryAdd(g.Key, g.First().Apply);

        var picked = new HashSet<TimelineEvent>(direct);
        foreach (var cab in cabs)
        {
            // window: from 15 min before the room (queue / card insert) to the cab's next room or 20 min after
            var nextRoom = events.FirstOrDefault(e => e.Ev == EventNames.RoomCreated && e.Match != matchId && e.Ts > t0 && e.Cabs.Contains(cab));
            var end = nextRoom?.Ts ?? t0.AddMinutes(20);
            var cabEvents = events.Where(e => e.Cab == cab && e.Ts >= t0.AddMinutes(-15) && e.Ts < end).ToList();
            var lastBefore = cabEvents.Where(e => e.Ts < t0 && e.Ev is "queue_start" or "card_insert").Select(e => e.Ts).DefaultIfEmpty(t0).Max();
            foreach (var e in cabEvents)
            {
                if (picked.Contains(e)) continue;
                if (e.Match != null && e.Match != matchId) continue;              // another match
                if (e.Room != 0 && e.Room != room) continue;
                bool take =
                    (e.Room == room && e.Room != 0) ||
                    (e.Apply != 0 && applyByCab.TryGetValue(cab, out var ap) && ap == e.Apply && e.Ts >= t0.AddMinutes(-15)) ||
                    (e.Ts >= t0.AddSeconds(-2) && e.Ev is not EventNames.RoomCreated) ||
                    (e.Ts >= lastBefore && e.Ts < t0 && e.Ev is EventNames.QueueStart or EventNames.CardInsert);
                if (take) picked.Add(e);
            }
        }

        foreach (var cab in cabs.Count > 0 ? cabs : new List<string> { "-" })
        {
            var mine = picked.Where(e => (e.Cab ?? "-") == cab && CabStages.Contains(e.Ev)).OrderBy(e => e.Ts).ThenBy(e => Array.IndexOf(CabStages, e.Ev)).ToList();
            // the room line goes where it happened: after this cab's search started, before it got the room
            if (anchor != null) mine.Insert(mine.FindLastIndex(e => e.Ts < anchor.Ts || (e.Ts == anchor.Ts && e.Ev is "queue_start" or "card_insert")) + 1, anchor);
            DateTimeOffset? prev = null;
            foreach (var e in mine)
            {
                result.Entries.Add(new TimelineEntry(e.Ts, cab, e.Src, e.Ev, Detail(e), prev is { } p ? (e.Ts - p).TotalSeconds : null));
                prev = e.Ts;
            }
            AddGaps(result, cab, mine, gaps);
        }
        return result;
    }

    private static void AddGaps(MatchTimelineResult r, string cab, List<TimelineEvent> mine, GapThresholds g)
    {
        TimelineEvent? First(string ev) => mine.FirstOrDefault(e => e.Ev == ev && (e.Cab == cab || e.Ev == EventNames.RoomCreated));
        void Check(string stage, string from, string to, double limit, string? fallbackTo = null)
        {
            if (limit <= 0) return;
            var a = First(from);
            var b = First(to) ?? (fallbackTo != null ? First(fallbackTo) : null);
            if (a == null) return;
            if (b == null)
            {
                // never reached the next stage: report when something later happened (a drop / room end)
                var later = mine.LastOrDefault(e => e.Ts > a.Ts && e.Ev is EventNames.Disconnect or EventNames.RoomEnded or EventNames.QueueStart);
                if (later != null && (later.Ts - a.Ts).TotalSeconds > limit)
                    r.Gaps.Add(new TimelineGap(cab, stage, from, later.Ev + " (stage never finished)", (later.Ts - a.Ts).TotalSeconds, limit));
                return;
            }
            var s = (b.Ts - a.Ts).TotalSeconds;
            if (s > limit) r.Gaps.Add(new TimelineGap(cab, stage, from, b.Ev, s, limit));
        }
        Check("fetch", EventNames.RoomCreated, EventNames.MatchFound, g.RoomFetchSeconds);
        Check("connect", EventNames.MatchFound, EventNames.PeerConnect, g.ConnectSeconds);
        Check("loading", EventNames.PeerConnect, EventNames.BattleStart, g.LoadingSeconds, EventNames.LoadEnd);
        Check("battle", EventNames.BattleStart, EventNames.ResultSaved, g.BattleSeconds);
        foreach (var w in mine.Where(e => e.Ev == EventNames.GapWarning && e.Cab == cab))
            if (!r.Gaps.Any(x => x.Stage == w.Field("stage")))
                r.Gaps.Add(new TimelineGap(cab, w.Field("stage") ?? "?", w.Field("after") ?? "?", "(live warning)",
                    Dbl(w.Field("waited_s")), Dbl(w.Field("limit_s"))));
    }

    private static readonly HashSet<string> DetailSkip = new() { "world" };

    private static string Detail(TimelineEvent e)
    {
        var parts = new List<string>();
        if (e.Ev == EventNames.RoomCreated && e.Cabs.Count > 0) parts.Add("cabs=" + string.Join(",", e.Cabs));
        if (e.Apply != 0) parts.Add("apply=" + e.Apply);
        foreach (var (k, v) in e.Fields)
        {
            if (DetailSkip.Contains(k)) continue;
            parts.Add($"{k}={v}");
        }
        return string.Join(" ", parts);
    }

    public static string Render(MatchTimelineResult r)
    {
        var sb = new StringBuilder();
        if (!r.Found)
        {
            sb.AppendLine($"No events for match {r.MatchId}.");
            return sb.ToString();
        }
        sb.AppendLine($"Match {r.MatchId}  room {r.Room}  {r.World}  cabs {string.Join(", ", r.Cabs)}");
        if (r.CreatedAt is { } c) sb.AppendLine($"Room created {c:yyyy-MM-dd HH:mm:ss.fff zzz}");
        foreach (var g in r.Entries.GroupBy(e => e.Cab))
        {
            sb.AppendLine();
            sb.AppendLine($"cab {g.Key}");
            foreach (var e in g)
                sb.AppendLine($"  {e.Ts:HH:mm:ss.fff}  {(e.SincePrev is { } s ? $"+{s,6:0.0}s" : "        ")}  {e.Src,-4} {e.Ev,-13} {e.Detail}");
        }
        sb.AppendLine();
        if (r.Gaps.Count == 0) sb.AppendLine("No stage over its threshold.");
        else
        {
            sb.AppendLine("Gaps over threshold:");
            foreach (var g in r.Gaps)
                sb.AppendLine($"  cab {g.Cab}: {g.Stage} {g.From} -> {g.To} took {g.Seconds:0.0}s (limit {g.Limit:0}s)");
        }
        return sb.ToString();
    }

    private static int Int(string? s) => int.TryParse(s, out var v) ? v : 0;
    private static double Dbl(string? s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
}
