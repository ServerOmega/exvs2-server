using System.Collections.Concurrent;
using System.Net;

namespace ServerInfinite.Handlers.Upload;

/// <summary>
/// Replay uploads are accepted only after PreSaveReplay issued that URL to the same cabinet address.
/// LM auto-upload (player id 0) uses the same ticket, so the LM path keeps working.
/// </summary>
public sealed class ReplayUploadGate
{
    private readonly ConcurrentDictionary<string, Ticket> _tickets = new(StringComparer.Ordinal);

    private sealed record Ticket(string Source, DateTime Until);

    public void Issue(string playerId, string replayTime, string? source)
    {
        if (string.IsNullOrEmpty(playerId) || string.IsNullOrEmpty(replayTime)) return;
        Prune();
        _tickets[Key(playerId, replayTime)] = new Ticket(Norm(source), DateTime.UtcNow.AddMinutes(15));
    }

    public bool Allow(string playerId, string replayTime, string? source)
    {
        Prune();
        if (!_tickets.TryGetValue(Key(playerId, replayTime), out var t)) return false;
        if (t.Until < DateTime.UtcNow) return false;
        return t.Source == Norm(source);
    }

    public static string? SourceOf(HttpContext? http)
    {
        var ip = http?.Connection.RemoteIpAddress;
        if (ip is { IsIPv4MappedToIPv6: true }) ip = ip.MapToIPv4();
        return ip?.ToString();
    }

    private static string Key(string playerId, string replayTime) => playerId + "/" + replayTime;

    private static string Norm(string? source) => (source ?? "").Trim();

    private void Prune()
    {
        var now = DateTime.UtcNow;
        foreach (var kv in _tickets)
            if (kv.Value.Until < now) _tickets.TryRemove(kv.Key, out _);
        if (_tickets.Count > 20_000)
            foreach (var kv in _tickets.OrderBy(x => x.Value.Until).Take(_tickets.Count - 10_000))
                _tickets.TryRemove(kv.Key, out _);
    }
}
