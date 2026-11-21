using System.Net.Http.Json;
using ServerInfinite.Matchmaking;

namespace ServerInfinite.PlayerList;

public interface IPresenceClient
{
    Task SendAsync(PresenceReport report, CancellationToken ct = default);
}

public sealed class InProcessPresenceClient : IPresenceClient
{
    private readonly PlayerPresenceStore _store;
    private readonly Func<double> _clock;

    public InProcessPresenceClient(PlayerPresenceStore store, Func<double>? clock = null)
    {
        _store = store;
        _clock = clock ?? (() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency);
    }

    public Task SendAsync(PresenceReport report, CancellationToken ct = default)
    {
        _store.Upsert(report, _clock());
        return Task.CompletedTask;
    }
}

public sealed class HttpPresenceClient : IPresenceClient
{
    private readonly HttpClient _http;
    private readonly string _url;

    public HttpPresenceClient(HttpClient http, string presenceUrl, string? sharedSecret = null)
    {
        _http = http;
        _url = presenceUrl;
        _http.Timeout = TimeSpan.FromSeconds(5);
        if (!string.IsNullOrEmpty(sharedSecret))
            _http.DefaultRequestHeaders.TryAddWithoutValidation(Lobbies.NetworkAccess.TagSecretHeader, sharedSecret);
    }

    public async Task SendAsync(PresenceReport report, CancellationToken ct = default)
    {
        using var res = await _http.PostAsJsonAsync(_url, report, ct);
        if (!res.IsSuccessStatusCode)
            throw new InvalidOperationException($"presence {(int)res.StatusCode}");
    }
}
