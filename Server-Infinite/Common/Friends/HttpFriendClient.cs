using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ServerInfinite.Matchmaking;

namespace ServerInfinite.Common.Friends;

/// <summary>
/// [exvs2-lobbies 2026-11-15] Card server → matchmaker /tag/friends API. Same base URL and X-Tag-Secret header as the
/// online tag client (/tag), so no new port, allowlist entry or secret is needed. Never sends card secrets.
/// </summary>
public sealed class HttpFriendClient : IFriendClient
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly HttpClient _http;
    private readonly string _base;

    /// <param name="tagBaseUrl">The /tag URL (for example http://host:28080/tag); /friends is appended.</param>
    public HttpFriendClient(HttpClient http, string tagBaseUrl, string? sharedSecret = null)
    {
        _http = http;
        _base = tagBaseUrl.TrimEnd('/') + "/friends";
        _http.Timeout = TimeSpan.FromSeconds(6);
        if (!string.IsNullOrEmpty(sharedSecret))
            _http.DefaultRequestHeaders.TryAddWithoutValidation(ServerInfinite.Lobbies.NetworkAccess.TagSecretHeader, sharedSecret);
    }

    public async Task<FriendOutcome> RequestAsync(uint from, string fromName, uint to, string source, CancellationToken ct = default)
    {
        var r = await _http.PostAsJsonAsync($"{_base}/request",
            new { fromPilotId = from, fromName = TagInviteStore.CleanName(fromName), toPilotId = to, source }, Json, ct);
        await EnsureOk(r, ct);
        return await r.Content.ReadFromJsonAsync<FriendOutcome>(Json, ct)
               ?? throw new InvalidOperationException("Empty friend-request response.");
    }

    public Task<IReadOnlyList<FriendOutcome>> AcceptAsync(uint by, string byName, IReadOnlyList<uint> others, CancellationToken ct = default) =>
        Bulk("accept", new { pilotId = by, name = TagInviteStore.CleanName(byName), others = FriendLimits.CleanIds(others) }, ct);

    public Task<IReadOnlyList<FriendOutcome>> DeclineAsync(uint by, IReadOnlyList<uint> others, CancellationToken ct = default) =>
        Bulk("decline", new { pilotId = by, others = FriendLimits.CleanIds(others) }, ct);

    public Task<IReadOnlyList<FriendOutcome>> RemoveAsync(uint by, IReadOnlyList<uint> others, bool deleteTagTeams, CancellationToken ct = default) =>
        Bulk("remove", new { pilotId = by, others = FriendLimits.CleanIds(others), deleteTagTeams }, ct);

    public Task<IReadOnlyList<FriendOutcome>> BlockAsync(uint by, IReadOnlyList<uint> targets, string source, bool deleteTagTeams, CancellationToken ct = default) =>
        Bulk("block", new { pilotId = by, others = FriendLimits.CleanIds(targets), source, deleteTagTeams }, ct);

    public Task<IReadOnlyList<FriendOutcome>> UnblockAsync(uint by, IReadOnlyList<uint> targets, CancellationToken ct = default) =>
        Bulk("unblock", new { pilotId = by, others = FriendLimits.CleanIds(targets) }, ct);

    public async Task<FriendPage> ListAsync(uint pilot, FriendQuery query, CancellationToken ct = default)
    {
        var q = query.Clamp();
        var url = $"{_base}/{pilot}?tab={Uri.EscapeDataString(q.Tab)}&sort={Uri.EscapeDataString(q.Sort)}&dir={q.Dir}" +
                  $"&page={q.Page}&pageSize={q.PageSize}" + (q.Q is null ? "" : $"&q={Uri.EscapeDataString(q.Q)}");
        var r = await _http.GetAsync(url, ct);
        await EnsureOk(r, ct);
        return await r.Content.ReadFromJsonAsync<FriendPage>(Json, ct) ?? new FriendPage();
    }

    public async Task<IReadOnlyList<uint>> BlockedIdsAsync(uint pilot, int max, CancellationToken ct = default)
    {
        var r = await _http.GetAsync($"{_base}/{pilot}/blocked?max={Math.Clamp(max, 0, 1000)}", ct);
        await EnsureOk(r, ct);
        return await r.Content.ReadFromJsonAsync<List<uint>>(Json, ct) ?? new List<uint>();
    }

    public async Task<IReadOnlyList<uint>> PlayedAsync(uint self, IReadOnlyList<uint> others, CancellationToken ct = default)
    {
        var r = await _http.PostAsJsonAsync($"{_base}/played",
            new { pilotId = self, others = others.Where(o => o != 0).Distinct().Take(FriendStore.MaxPlayedOthers).ToArray() }, Json, ct);
        await EnsureOk(r, ct);
        var b = await r.Content.ReadFromJsonAsync<PlayedBody>(Json, ct);
        return b?.Updated ?? new List<uint>();
    }

    private sealed class PlayedBody { public List<uint> Updated { get; set; } = new(); }

    private async Task<IReadOnlyList<FriendOutcome>> Bulk(string path, object body, CancellationToken ct)
    {
        var r = await _http.PostAsJsonAsync($"{_base}/{path}", body, Json, ct);
        await EnsureOk(r, ct);
        var b = await r.Content.ReadFromJsonAsync<BulkBody>(Json, ct);
        return b?.Results ?? new List<FriendOutcome>();
    }

    private static async Task EnsureOk(HttpResponseMessage r, CancellationToken ct)
    {
        if (r.IsSuccessStatusCode) return;
        switch ((int)r.StatusCode)
        {
            case 401:
                throw new InvalidOperationException(
                    "The matchmaker refused this card server: OnlineTag.TagSecret in server.json is missing or does not match the matchmaker's.");
            case 403:
                throw new InvalidOperationException("The matchmaker refused this card server's network address (Security.AccessMode).");
            case 429:
                throw new InvalidOperationException("The matchmaker is rate limiting this card server; try again in a few seconds.");
            case 404 or 405:
                throw new InvalidOperationException(
                    "The matchmaker does not support friends yet (it needs the 2026-11-15 friend-request update), or Friends.Enabled is false there.");
        }
        string? err = null;
        try { err = (await r.Content.ReadFromJsonAsync<ErrorBody>(Json, ct))?.Error; } catch { }
        throw new InvalidOperationException(err ?? $"Friends request failed ({(int)r.StatusCode}).");
    }

    private sealed class BulkBody { public List<FriendOutcome> Results { get; set; } = new(); }
    private sealed class ErrorBody { public string? Error { get; set; } }
}
