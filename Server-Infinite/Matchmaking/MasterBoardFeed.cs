using System.Globalization;
using System.Text.Json;
using Exvs2.Master.Protocol;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [exvs2-lobbies 2026-12-06 combined board] GET /fed/v1/board?board=class-solo|class-team|mix: this matchmaker's board for a
/// master that merges every listed server's board into one (docs/COMBINED-BOARD.md). Read-only and signed: the master signs
/// the request with the same per-server key it issued for heartbeats (MasterSigning: X-Master-Server / -Timestamp / -Nonce /
/// -Signature over GET + path and query + empty body), so only a master this server publishes to can read it, a captured
/// heartbeat can't be replayed here (different method and path), and a captured pull can't be replayed (nonce, timestamp).
/// Rows carry the one-way player id (<see cref="BoardPid"/>), the name (none when hidden) and the numbers: what this board shows
/// (<c>confirmed</c>) and the card's own lifetime total (<c>reported</c>). Never the board key, a card id, a pilot id, an access
/// code or an address. Every refusal is generic (the same 401 for an unknown id, a bad signature, a stale clock or a replay).
/// </summary>
public sealed class MasterBoardFeed(
    LeaderboardStore store,
    Func<IReadOnlyList<(string Id, byte[] Key)>> credentials,
    Func<bool> enabled,
    Func<DateTime>? utcNow = null,
    int skewSeconds = 60)
{
    public const string Path = "/fed/v1/board";
    public const int MaxRows = 20_000, MaxNonces = 20_000;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly Func<DateTime> _now = utcNow ?? (() => DateTime.UtcNow);
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTime> _seen = new(StringComparer.Ordinal);

    public sealed record Reply(int Status, string Body);

    public static string SignedPath(string board) => Path + "?board=" + board;

    private static Reply Refuse(int status, string error) => new(status, JsonSerializer.Serialize(new { error }));

    public Reply Handle(string? boardName, string? serverId, string? timestamp, string? nonce, string? signature)
    {
        if (!enabled()) return Refuse(404, "not-found");
        var board = LeaderboardBoards.Normalize(boardName);
        if (board is null) return Refuse(400, "board must be class-solo, class-team or mix.");
        if (!MasterSigning.IsServerId(serverId) || string.IsNullOrEmpty(signature) || !MasterSigning.IsNonce(nonce)
            || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var ts))
            return Refuse(401, "unauthorized");
        var now = _now();
        var at = DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(ts, 0, 253402300799)).UtcDateTime;
        if (Math.Abs((now - at).TotalSeconds) > Math.Max(10, skewSeconds)) return Refuse(401, "unauthorized");
        var path = SignedPath(board);
        var ok = false;
        foreach (var (id, key) in credentials())
            if (string.Equals(id, serverId, StringComparison.Ordinal) && MasterSigning.Verify(key, "GET", path, ts, nonce!, ReadOnlySpan<byte>.Empty, signature!)) { ok = true; break; }
        if (!ok) return Refuse(401, "unauthorized");
        if (!UseNonce(serverId + "\n" + nonce, now, now.AddSeconds(Math.Max(10, skewSeconds) * 2 + 5))) return Refuse(401, "unauthorized");

        var rows = store.AggregatorRows(board).Take(MaxRows).Select(r => new
        {
            pid = r.Pid, name = r.Name, hidden = string.IsNullOrEmpty(r.Name),   // [2026-12-13 show names]
            confirmed = Stats(r.Confirmed), reported = r.Reported is null ? null : Stats(r.Reported), snapshot = r.Reported is not null,
        }).ToList();
        return new Reply(200, JsonSerializer.Serialize(new
        {
            service = "exvs2-matchmaking", v = 1, board, generatedAt = new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc)).ToUnixTimeSeconds(), rows,
        }, Json));
    }

    private static object Stats(LeaderboardStats s) => new { wins = s.Wins, losses = s.Losses, classId = s.ClassId, grade = s.Grade, rate = s.Rate, topSuitId = s.TopSuitId };

    private bool UseNonce(string key, DateTime now, DateTime expires)
    {
        lock (_gate)
        {
            if (_seen.Count >= MaxNonces / 2)
                foreach (var old in _seen.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList()) _seen.Remove(old);
            if (_seen.TryGetValue(key, out var exp) && exp > now) return false;
            if (_seen.Count >= MaxNonces) return false;
            _seen[key] = expires;
            return true;
        }
    }
}
