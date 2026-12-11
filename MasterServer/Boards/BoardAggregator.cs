using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Exvs2.Master.Auth;
using Exvs2.Master.Protocol;
using Exvs2.Master.Registry;
using Microsoft.Extensions.Options;

namespace Exvs2.Master.Boards;

/// <summary>
/// [exvs2-lobbies 2026-12-06 combined board] Every <c>BoardPullSeconds</c>: asks each verified, listed server for its signed
/// board (GET {endpoint}/fed/v1/board, signed with the key this master issued that server), keeps each server's last good
/// answer for <c>BoardKeepSeconds</c>, and merges them with <see cref="CombinedBoard"/> into the cached boards that
/// GET /api/v1/leaderboard/{board} serves. One server being down or slow never blocks the others; it is skipped (named, from
/// its public list entry) until it answers again. Feeds never leave this class: the public reply has no player id of any kind.
/// Same SSRF rules as the endpoint check (no private addresses unless AllowPrivateEndpoints; no redirects).
/// </summary>
public sealed class BoardAggregator : BackgroundService
{
    public static readonly string[] Boards = ["class-solo", "class-team", "mix"];
    private const int MaxSkippedNames = 8;

    public sealed record ServersNote(int Listed, int Answered, IReadOnlyList<string> Skipped);
    public sealed record Snapshot(DateTime UpdatedUtc, ServersNote Servers, IReadOnlyDictionary<string, CombinedBoard.Page> Pages);

    private sealed class Held
    {
        public DateTime At;
        public readonly Dictionary<string, IReadOnlyList<CombinedBoard.FeedRow>> Boards = new(StringComparer.Ordinal);
    }

    private readonly ServerRegistry _registry;
    private readonly KeyStore _keys;
    private readonly IOptionsMonitor<MasterOptions> _opt;
    private readonly IClock _clock;
    private readonly ILogger<BoardAggregator> _log;
    private readonly HttpClient _http;
    private readonly Dictionary<string, Held> _held = new(StringComparer.Ordinal);   // by server id; only RunOnce touches it
    private volatile Snapshot? _snapshot;

    public BoardAggregator(ServerRegistry registry, KeyStore keys, IOptionsMonitor<MasterOptions> opt, IClock clock, ILogger<BoardAggregator> log, HttpMessageHandler? handler = null)
    {
        _registry = registry; _keys = keys; _opt = opt; _clock = clock; _log = log;
        handler ??= new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (ctx, ct) =>
            {
                var addrs = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct);
                if (!_opt.CurrentValue.AllowPrivateEndpoints) addrs = addrs.Where(a => !EndpointRules.IsPrivate(a)).ToArray();
                if (addrs.Length == 0) throw new HttpRequestException("endpoint resolves to no public address");
                var s = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try { await s.ConnectAsync(addrs, ctx.DnsEndPoint.Port, ct); return new NetworkStream(s, ownsSocket: true); }
                catch { s.Dispose(); throw; }
            },
        };
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("exvs2-master/1");
    }

    /// <summary>The merged boards from the last pass, or null before the first one (or when no server has answered yet).</summary>
    public Snapshot? Current => _snapshot;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(3), stop); } catch (OperationCanceledException) { return; }
        while (!stop.IsCancellationRequested)
        {
            try { if (_opt.CurrentValue.CombinedBoard) await RunOnce(stop); else _snapshot = null; }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning("combined board pass failed: {Error}", ex.Message); }
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(_opt.CurrentValue.BoardPullSeconds, 5, 3600)), stop); } catch (OperationCanceledException) { break; }
        }
    }

    internal async Task RunOnce(CancellationToken ct)
    {
        var o = _opt.CurrentValue;
        var now = _clock.UtcNow;
        var listed = _registry.All().Where(e => !_registry.IsStale(e) && e.Data.Listed && _keys.Find(e.Id)?.Enabled == true).OrderBy(e => e.Id, StringComparer.Ordinal).ToList();
        var eligible = listed.Where(e => e.Verified).ToList();
        foreach (var gone in _held.Keys.Except(eligible.Select(e => e.Id)).ToList()) _held.Remove(gone);

        using var gate = new SemaphoreSlim(4);
        var results = await Task.WhenAll(eligible.Select(async e =>
        {
            await gate.WaitAsync(ct);
            try { return (e.Id, Feed: await PullServer(e, o, ct)); }
            finally { gate.Release(); }
        }));
        foreach (var (id, feed) in results)
        {
            if (feed is null) continue;
            _held[id] = feed;
            feed.At = now;
        }

        var keep = TimeSpan.FromSeconds(Math.Max(30, o.BoardKeepSeconds));
        var used = eligible.Where(e => _held.TryGetValue(e.Id, out var h) && now - h.At <= keep).ToList();
        foreach (var e in eligible.Except(used)) _held.Remove(e.Id);
        var skipped = listed.Except(used).Select(e => Clean(e.Data.Name, e.Id)).Distinct(StringComparer.Ordinal).Take(MaxSkippedNames).ToList();
        if (used.Count == 0) { _snapshot = null; return; }

        var pages = new Dictionary<string, CombinedBoard.Page>(StringComparer.Ordinal);
        foreach (var board in Boards)
        {
            var feeds = used.Where(e => _held[e.Id].Boards.ContainsKey(board)).Select(e => new CombinedBoard.ServerFeed(e.Id, _held[e.Id].Boards[board])).ToList();
            pages[board] = CombinedBoard.Merge(board, feeds, Math.Max(1, o.BoardMinMatches), Math.Clamp(o.BoardMaxRows, 1, 1000));
        }
        _snapshot = new Snapshot(new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc),
            new ServersNote(listed.Count, used.Count, skipped), pages);
    }

    private static string Clean(string? name, string id)
    {
        var n = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return n.Length > 0 ? n : "A server";
    }

    /// <summary>All three boards from one server, or null when any failed (its last good answer is kept instead).</summary>
    private async Task<Held?> PullServer(ServerRegistry.Entry e, MasterOptions o, CancellationToken ct)
    {
        var key = _keys.Find(e.Id);
        if (key is null || !key.Enabled || key.KeyBytes.Length == 0) return null;
        var held = new Held();
        foreach (var board in Boards)
        {
            var rows = await PullBoard(e, key.KeyBytes, board, o, ct);
            if (rows is null) return null;
            held.Boards[board] = rows;
        }
        return held;
    }

    private async Task<IReadOnlyList<CombinedBoard.FeedRow>?> PullBoard(ServerRegistry.Entry e, byte[] key, string board, MasterOptions o, CancellationToken ct)
    {
        var path = "/fed/v1/board?board=" + board;
        var ts = new DateTimeOffset(_clock.UtcNow).ToUnixTimeSeconds();
        var nonce = MasterSigning.NewNonce();
        using var req = new HttpRequestMessage(HttpMethod.Get, e.Endpoint.TrimEnd('/') + path);
        req.Headers.Add(MasterSigning.HeaderServer, e.Id);
        req.Headers.Add(MasterSigning.HeaderTimestamp, ts.ToString());
        req.Headers.Add(MasterSigning.HeaderNonce, nonce);
        req.Headers.Add(MasterSigning.HeaderSignature, MasterSigning.Sign(key, "GET", path, ts, nonce, ReadOnlySpan<byte>.Empty));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Math.Clamp(o.BoardTimeoutMs, 500, 60000));
        try
        {
            using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!res.IsSuccessStatusCode) { _log.LogInformation("server {Id}: board {Board} not available (status {Status})", e.Id, board, (int)res.StatusCode); return null; }
            await using var stream = await res.Content.ReadAsStreamAsync(cts.Token);
            var max = Math.Clamp(o.BoardMaxBytes, 10_000, 64_000_000);
            using var ms = new MemoryStream();
            var buf = new byte[16384];
            int n;
            while ((n = await stream.ReadAsync(buf, cts.Token)) > 0)
            {
                if (ms.Length + n > max) { _log.LogInformation("server {Id}: board {Board} too large", e.Id, board); return null; }
                ms.Write(buf, 0, n);
            }
            return Parse(ms.ToArray(), board);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { _log.LogInformation("server {Id}: board {Board} timed out", e.Id, board); return null; }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or SocketException or InvalidOperationException)
        { _log.LogInformation("server {Id}: board {Board} failed ({Error})", e.Id, board, ex.GetType().Name); return null; }
    }

    /// <summary>A feed from one server. Anything that doesn't look like this server's board (wrong service or board, no rows) is
    /// rejected as a whole; individual rows are clamped by <see cref="CombinedBoard.Merge"/>.</summary>
    internal static IReadOnlyList<CombinedBoard.FeedRow>? Parse(byte[] json, string board)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (!root.TryGetProperty("service", out var svc) || svc.GetString() != "exvs2-matchmaking") return null;
        if (!root.TryGetProperty("board", out var b) || b.GetString() != board) return null;
        if (!root.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array) return null;
        var list = new List<CombinedBoard.FeedRow>();
        foreach (var r in rows.EnumerateArray())
        {
            if (list.Count >= CombinedBoard.MaxRowsPerServer) break;
            if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("pid", out var pid) || pid.ValueKind != JsonValueKind.String) continue;
            var conf = Stats(r, "confirmed");
            if (conf is null) continue;
            var name = r.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String ? nm.GetString() : null;
            var hidden = r.TryGetProperty("hidden", out var h) && h.ValueKind == JsonValueKind.True;
            // [2026-12-08] "snapshot": false = confirmed matches here, no snapshot of the card here (see CombinedBoard.FeedRow.NoSnapshot)
            var noSnapshot = r.TryGetProperty("snapshot", out var sn) && sn.ValueKind == JsonValueKind.False;
            list.Add(new CombinedBoard.FeedRow(pid.GetString()!, name, hidden, conf, noSnapshot ? null : Stats(r, "reported"), noSnapshot));
        }
        return list;
    }

    private static CombinedBoard.Stats? Stats(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out var s) || s.ValueKind != JsonValueKind.Object) return null;
        uint U(string p) => s.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetUInt32(out var u) ? u : 0;
        var rate = s.TryGetProperty("rate", out var rv) && rv.ValueKind == JsonValueKind.Number && rv.TryGetSingle(out var f) && float.IsFinite(f) ? f : 0f;
        return new CombinedBoard.Stats(U("wins"), U("losses"), U("classId"), U("grade"), rate, U("topSuitId"));
    }

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }
}
