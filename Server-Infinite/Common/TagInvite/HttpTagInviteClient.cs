using System.Net.Http.Json;
using System.Text.Json;
using ServerInfinite.Matchmaking;

namespace ServerInfinite.Common.TagInvites;

public sealed class HttpTagInviteClient : ITagInviteClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private readonly HttpClient _http;
    private readonly string _base;

    public HttpTagInviteClient(HttpClient http, string inviteBaseUrl, string? sharedSecret = null)
    {
        _http = http;
        _base = inviteBaseUrl.TrimEnd('/');
        _http.Timeout = TimeSpan.FromSeconds(8);
        // security hardening 2026-11-15: the matchmaker's /tag API requires OnlineTag.TagSecret in this header.
        if (!string.IsNullOrEmpty(sharedSecret))
            _http.DefaultRequestHeaders.TryAddWithoutValidation(ServerInfinite.Lobbies.NetworkAccess.TagSecretHeader, sharedSecret);
    }

    public async Task<string> CreateAsync(uint creatorPilotId, string creatorName, CancellationToken ct = default)
    {
        var r = await _http.PostAsJsonAsync($"{_base}/invites", new { pilotId = creatorPilotId, name = creatorName }, ct);
        await EnsureOk(r, ct);
        var body = await r.Content.ReadFromJsonAsync<CreateBody>(Json, ct)
                   ?? throw new InvalidOperationException("Empty create-invite response.");
        if (string.IsNullOrWhiteSpace(body.Code))
            throw new InvalidOperationException(body.Error ?? "The matchmaker did not return a partner code.");
        return body.Code;
    }

    public async Task<TagInvite> JoinAsync(string code, uint partnerPilotId, string partnerName, CancellationToken ct = default)
    {
        var r = await _http.PostAsJsonAsync($"{_base}/invites/join",
            new { code, pilotId = partnerPilotId, name = partnerName }, ct);
        if (!r.IsSuccessStatusCode)
        {
            await EnsureAuthorized(r);
            var err = await ReadError(r, ct);
            throw new InvalidOperationException(err ?? $"Join failed ({(int)r.StatusCode}).");
        }
        var inv = await r.Content.ReadFromJsonAsync<TagInvite>(Json, ct)
                  ?? throw new InvalidOperationException("Empty join-invite response.");
        return inv;
    }

    public async Task<TagInvite?> GetAsync(string code, CancellationToken ct = default)
    {
        var r = await _http.GetAsync($"{_base}/invites/{Uri.EscapeDataString(TagInviteStore.Normalize(code))}", ct);
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        await EnsureOk(r, ct);
        return await r.Content.ReadFromJsonAsync<TagInvite>(Json, ct);
    }

    public async Task<IReadOnlyList<TagInvite>> ForPilotAsync(uint wirePilotId, CancellationToken ct = default)
    {
        var r = await _http.GetAsync($"{_base}/invites/for/{wirePilotId}", ct);
        await EnsureOk(r, ct);
        var list = await r.Content.ReadFromJsonAsync<List<TagInvite>>(Json, ct);
        return list ?? (IReadOnlyList<TagInvite>)Array.Empty<TagInvite>();
    }

    public async Task RegisterSearchAsync(uint amId, IEnumerable<string> codes, CancellationToken ct = default)
    {
        var r = await _http.PostAsJsonAsync($"{_base}/register", new { amId, codes = codes.ToArray() }, ct);
        await EnsureOk(r, ct);
    }

    public async Task<TagInvite> UpdateSettingsAsync(string code, uint byPilotId, TagTeamSettings settings, CancellationToken ct = default)
    {
        var r = await _http.PostAsJsonAsync(
            $"{_base}/invites/{Uri.EscapeDataString(TagInviteStore.Normalize(code))}/settings",
            new
            {
                pilotId = byPilotId,
                teamName = settings.TeamName,
                backgroundPartsId = settings.BackgroundPartsId,
                effectId = settings.EffectId,
                emblemId = settings.EmblemId,
                bgmId = settings.BgmId,
                nameColorId = settings.NameColorId,
            }, ct);
        if (!r.IsSuccessStatusCode)
        {
            await EnsureAuthorized(r);
            var err = await ReadError(r, ct);
            throw new InvalidOperationException(err ?? $"Update settings failed ({(int)r.StatusCode}).");
        }
        return await r.Content.ReadFromJsonAsync<TagInvite>(Json, ct)
               ?? throw new InvalidOperationException("Empty settings response.");
    }

    public async Task UpdateNameAsync(uint wirePilotId, string name, CancellationToken ct = default)
    {
        var clean = TagInviteStore.CleanName(name);
        if (wirePilotId == 0 || clean.Length == 0) return;
        var r = await _http.PostAsJsonAsync($"{_base}/names", new { pilotId = wirePilotId, name = clean }, ct);
        await EnsureOk(r, ct);
    }

    public async Task<bool> DeleteAsync(string code, uint byPilotId, CancellationToken ct = default)
    {
        var r = await _http.PostAsJsonAsync(
            $"{_base}/invites/{Uri.EscapeDataString(TagInviteStore.Normalize(code))}/delete",
            new { pilotId = byPilotId }, ct);
        if (!r.IsSuccessStatusCode)
        {
            await EnsureAuthorized(r);
            if ((int)r.StatusCode is 404 or 405)
                throw new InvalidOperationException(
                    "The matchmaker does not support deleting cross-server teams yet (it needs the 2026-11-15 team-delete update).");
            var err = await ReadError(r, ct);
            throw new InvalidOperationException(err ?? $"Delete failed ({(int)r.StatusCode}).");
        }
        var body = await r.Content.ReadFromJsonAsync<DeleteBody>(Json, ct);
        return body?.Deleted ?? false;
    }

    /// <summary>401 / 403 / 429 from the matchmaker's security guard become a readable message (no secret in it).</summary>
    private static Task EnsureAuthorized(HttpResponseMessage r)
    {
        switch ((int)r.StatusCode)
        {
            case 401:
                throw new InvalidOperationException(
                    "The matchmaker refused this card server: OnlineTag.TagSecret in server.json is missing or does not match the matchmaker's.");
            case 403:
                throw new InvalidOperationException("The matchmaker refused this card server's network address (Security.AccessMode).");
            case 429:
                throw new InvalidOperationException("The matchmaker is rate limiting this card server; try again in a few seconds.");
        }
        return Task.CompletedTask;
    }

    private static async Task EnsureOk(HttpResponseMessage r, CancellationToken ct)
    {
        if (r.IsSuccessStatusCode) return;
        await EnsureAuthorized(r);
        r.EnsureSuccessStatusCode();
    }

    private static async Task<string?> ReadError(HttpResponseMessage r, CancellationToken ct)
    {
        try
        {
            var body = await r.Content.ReadFromJsonAsync<CreateBody>(Json, ct);
            return body?.Error ?? body?.Message;
        }
        catch
        {
            return null;
        }
    }

    private sealed class DeleteBody
    {
        public bool Deleted { get; set; }
    }

    private sealed class CreateBody
    {
        public string? Code { get; set; }
        public string? Error { get; set; }
        public string? Message { get; set; }
    }
}
