// exvs2-lobbies 2026-11-20 federation F3 (docs/FEDERATION.md 13): self-signed server descriptors, kept by highest seq,
// served at GET /api/v1/descriptors and pulled from other masters (gossip). A master can withhold descriptors but never
// forge or roll one back: each is signed by the server's own key and its id is the hash of that key.
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;

namespace Exvs2.Master.Registry;

public sealed class DescriptorStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (FedDescriptorInfo Info, DateTime ReceivedAt, string Source)> _d = new(StringComparer.Ordinal);
    private readonly Func<int> _max;
    private readonly IClock _clock;

    public DescriptorStore(IClock clock, Func<int> max) { _clock = clock; _max = max; }

    public int Count { get { lock (_gate) return _d.Count; } }

    /// <summary>Keep the descriptor if it verifies and is newer than what we have. Returns "stored", "older", "full" or an error.</summary>
    public string Offer(JsonNode? node, string source)
    {
        var now = new DateTimeOffset(_clock.UtcNow, TimeSpan.Zero);
        if (!FedDescriptor.TryVerify(node, now, out var info, out var err)) return err;
        lock (_gate)
        {
            Prune(now);
            if (_d.TryGetValue(info!.ServerId, out var have) && have.Info.Seq >= info.Seq) return "older";
            if (!_d.ContainsKey(info.ServerId) && _d.Count >= Math.Max(10, _max())) return "full";
            _d[info.ServerId] = (info, _clock.UtcNow, source);
            return "stored";
        }
    }

    public List<JsonObject> All()
    {
        var now = new DateTimeOffset(_clock.UtcNow, TimeSpan.Zero);
        lock (_gate)
        {
            Prune(now);
            return _d.Values.OrderBy(v => v.Info.ServerId, StringComparer.Ordinal).Select(v => (JsonObject)v.Info.Raw.DeepClone()).ToList();
        }
    }

    /// <summary>[fed-release] The newest valid descriptor that names this endpoint (normalized), else null.</summary>
    public FedDescriptorInfo? FindByEndpoint(string endpoint, bool allowPrivate)
    {
        var now = new DateTimeOffset(_clock.UtcNow, TimeSpan.Zero);
        lock (_gate)
        {
            Prune(now);
            return _d.Values.Select(v => v.Info)
                .Where(i => EndpointRules.Normalize(i.Endpoint, allowPrivate, out _) == endpoint)
                .OrderByDescending(i => i.IssuedAt).FirstOrDefault();
        }
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var k in _d.Where(kv => kv.Value.Info.ExpiresAt <= now).Select(kv => kv.Key).ToList()) _d.Remove(k);
    }
}

/// <summary>Pulls descriptors from the masters in Master:GossipPeers every GossipEverySeconds. A peer master that is
/// down is simply skipped; the next round tries again.</summary>
public sealed class GossipService : BackgroundService
{
    private readonly DescriptorStore _store;
    private readonly Microsoft.Extensions.Options.IOptionsMonitor<MasterOptions> _opt;
    private readonly ILogger<GossipService> _log;
    private readonly ServerRegistry? _registry;
    private readonly HttpClient _http;
    /// <summary>When set, each gossip round also pulls that peer's ban list and merges it.</summary>
    public Exvs2.Master.Protocol.BanLog? Bans { get; set; }
    public int Rounds, Stored, Failures, Relayed, BansMerged;

    public GossipService(DescriptorStore store, Microsoft.Extensions.Options.IOptionsMonitor<MasterOptions> opt, ILogger<GossipService> log,
        ServerRegistry? registry = null, HttpMessageHandler? handler = null)
    {
        _store = store; _opt = opt; _log = log; _registry = registry;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(5) };
    }

    public async Task RoundAsync(CancellationToken ct)
    {
        Rounds++;
        foreach (var url in _opt.CurrentValue.GossipPeers.Where(u => Uri.TryCreate(u, UriKind.Absolute, out _)).Distinct())
        {
            try
            {
                var text = await _http.GetStringAsync(url.TrimEnd('/') + MasterSigning.DescriptorsPath, ct);
                if (text.Length > 4_000_000) continue;
                if (JsonNode.Parse(text)?["descriptors"] is not JsonArray a) continue;
                foreach (var d in a.Take(2000))
                    if (_store.Offer(d?.DeepClone(), "gossip:" + new Uri(url).Host) == "stored") Stored++;
                // [2026-11-23 fed-release] the peer's live list too (after its descriptors: rows are checked against them)
                if (_registry is not null && _opt.CurrentValue.RelayPeerLists)
                {
                    var list = await _http.GetStringAsync(url.TrimEnd('/') + MasterSigning.ListPath + "?limit=500", ct);
                    if (list.Length <= 4_000_000 && System.Text.Json.JsonSerializer.Deserialize<ServerListReply>(list) is { } reply)
                        Relayed += _registry.OfferRelayed(reply.Servers.Take(500), PeerName(url), _store);
                }
                if (Bans is not null)
                {
                    var bans = await _http.GetStringAsync(url.TrimEnd('/') + MasterSigning.BansPath, ct);
                    if (bans.Length <= 512_000 && System.Text.Json.Nodes.JsonNode.Parse(bans)?["records"] is System.Text.Json.Nodes.JsonArray arr)
                    {
                        var rows = new List<BanRecord>();
                        var camel = new JsonSerializerOptions(JsonSerializerDefaults.Web);
                        foreach (var item in arr.Take(BanLog.MaxRecords))
                        {
                            if (item is null) continue;
                            try
                            {
                                var row = item.Deserialize<BanRecord>(camel);
                                if (row is not null) rows.Add(row);
                            }
                            catch (JsonException) { }
                        }
                        BansMerged += Bans.MergeAll(rows);
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            {
                Failures++;
                _log.LogDebug("gossip: {Peer} unreachable: {Error}", new Uri(url).Host, ex.GetType().Name);
            }
        }
    }

    private static string PeerName(string url) { var u = new Uri(url); return u.IsDefaultPort ? u.Host : u.Host + ":" + u.Port; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (_opt.CurrentValue.GossipPeers.Count > 0) await RoundAsync(ct);
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(_opt.CurrentValue.GossipEverySeconds, 5, 3600)), ct); }
            catch (OperationCanceledException) { break; }
        }
    }
}
