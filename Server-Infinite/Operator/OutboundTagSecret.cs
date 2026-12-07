using ServerInfinite.Lobbies;

namespace ServerInfinite.Operator;

/// <summary>
/// [exvs2-lobbies 2026-11-23] Lets a rotated <c>OnlineTag.TagSecret</c> take effect without a restart:
/// the operator Settings write updates the live config, <see cref="Apply"/> refreshes the
/// <c>X-Tag-Secret</c> header on every outbound /tag HttpClient, and SecurityGuardMiddleware
/// reads the live secret on each request. Never logs the secret.
/// </summary>
public sealed class OutboundTagSecret
{
    private readonly List<HttpClient> _clients = new();
    private readonly object _gate = new();

    /// <summary>Remember an outbound /tag client so a later rotation can update its header.</summary>
    public void Track(HttpClient http)
    {
        ArgumentNullException.ThrowIfNull(http);
        lock (_gate) if (!_clients.Contains(http)) _clients.Add(http);
    }

    /// <summary>Set or clear <c>X-Tag-Secret</c> on every tracked client. Does not log the value.</summary>
    public void Apply(string? secret)
    {
        lock (_gate)
        {
            foreach (var http in _clients)
            {
                http.DefaultRequestHeaders.Remove(NetworkAccess.TagSecretHeader);
                if (!string.IsNullOrEmpty(secret))
                    http.DefaultRequestHeaders.TryAddWithoutValidation(NetworkAccess.TagSecretHeader, secret);
            }
        }
    }
}
