// [exvs2-lobbies 2026-11-20 federation F2/F3] HTTP transport, identity file, master discovery and the background loop.
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using Microsoft.Extensions.Options;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Federation;

public sealed class HttpFedTransport : IFedTransport
{
    private readonly HttpClient _http;
    public HttpFedTransport(HttpClient http) => _http = http;

    public async Task<FedHttpResult> SendAsync(string baseUrl, string method, string path, IReadOnlyDictionary<string, string> headers, byte[] body, int timeoutMs, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Math.Clamp(timeoutMs, 200, 30_000));
        using var req = new HttpRequestMessage(new HttpMethod(method), baseUrl.TrimEnd('/') + path);
        foreach (var kv in headers) req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        if (method == "POST")
        {
            req.Content = new ByteArrayContent(body);
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        var len = res.Content.Headers.ContentLength;
        if (len > FedSigning.MaxBodyBytes) throw new InvalidDataException("reply too large");
        var bytes = await res.Content.ReadAsByteArrayAsync(cts.Token);
        if (bytes.Length > FedSigning.MaxBodyBytes) throw new InvalidDataException("reply too large");
        var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in res.Headers) h[kv.Key] = string.Join(",", kv.Value);
        return new FedHttpResult((int)res.StatusCode, bytes, h);
    }
}

public static class FedIdentityFile
{
    /// <summary>Load the identity key, or create it (owner-only file) on first start.</summary>
    public static FedKey LoadOrCreate(string path, Action<string>? log = null)
    {
        if (File.Exists(path))
        {
            var text = File.ReadAllText(path).Trim();
            return FedKey.FromPkcs8(Convert.FromBase64String(text));
        }
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var key = FedKey.Create();
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, Convert.ToBase64String(key.ExportPkcs8()));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, path, overwrite: false);
        log?.Invoke($"federation: created identity key, server id {key.ServerId}");
        return key;
    }
}

/// <summary>Runs <see cref="FederationNode.TickAsync"/> every PushIntervalMs and keeps the peer cache on disk.</summary>
public sealed class FederationService : BackgroundService
{
    private readonly FederationNode _node;
    private readonly FederationConfigurations _cfg;
    private readonly string _cachePath;
    private readonly ILogger<FederationService> _log;

    public FederationService(FederationNode node, IOptions<CardServerConfig> cfg, string baseDir, ILogger<FederationService> log)
    {
        _node = node;
        _cfg = cfg.Value.Federation;
        _cachePath = Path.IsPathRooted(_cfg.PeerCacheFile) ? _cfg.PeerCacheFile : Path.Combine(baseDir, _cfg.PeerCacheFile);
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!_cfg.Enabled) return;
        try { if (File.Exists(_cachePath)) _node.LoadPeerCache(JsonNode.Parse(await ReadCache(ct))); }
        catch (Exception ex) when (ex is JsonException or IOException) { _log.LogWarning("federation: peer cache unreadable: {Error}", ex.Message); }
        _log.LogInformation("federation: server id {Id}, shared queues {Queues}, {Peers} peer(s)", _node.SelfId, _node.SharedQueues, _node.Peers.Count);
        var lastSave = DateTime.MinValue;
        var lastJson = "";
        while (!ct.IsCancellationRequested)
        {
            try { await _node.TickAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.LogWarning(ex, "federation tick failed"); }
            // save when a descriptor changed (at most every 10 s), so a restart while every master is down still finds peers
            var json = _node.PeerCache().ToJsonString();
            if (json != lastJson && DateTime.UtcNow - lastSave > TimeSpan.FromSeconds(10))
            {
                lastSave = DateTime.UtcNow;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_cachePath))!);
                    var tmp = _cachePath + ".tmp";
                    await File.WriteAllTextAsync(tmp, json, ct);
                    File.Move(tmp, _cachePath, overwrite: true);
                    lastJson = json;
                }
                catch (IOException ex) { _log.LogDebug("federation: peer cache not saved: {Error}", ex.Message); }
            }
            try { await Task.Delay(Math.Clamp(_cfg.PushIntervalMs, 200, 10_000), ct); } catch (OperationCanceledException) { break; }
        }
        // [T0] write what is still queued (records / claims) before the process exits
        try { _node.Watch?.Pump(); } catch (Exception ex) { _log.LogWarning("matchlog: final write failed: {Error}", ex.GetType().Name); }
    }

    // keep the file reading on the instance path
    private async Task<string> ReadCache(CancellationToken ct) => await File.ReadAllTextAsync(_cachePath, ct);
}

/// [2026-12-13 master-list peers]
/// <summary>Polls the trusted master lists every PollSeconds (only with Federation.Enabled and MasterListPeers.Enabled).</summary>
public sealed class MasterListPeerService : BackgroundService
{
    private readonly MasterListPeerSync? _sync;
    private readonly int _seconds;

    public MasterListPeerService(MasterListPeerSync? sync, int seconds) { _sync = sync; _seconds = Math.Clamp(seconds, 15, 3600); }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (_sync is null || _sync.Urls.Count == 0) return;
        try { await Task.Delay(TimeSpan.FromSeconds(2), ct); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            try { await _sync.PollAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception) { /* logged as a failed poll next time; never fatal */ }
            try { await Task.Delay(TimeSpan.FromSeconds(_seconds), ct); } catch (OperationCanceledException) { break; }
        }
    }
}

/// <summary>[F3] Descriptors from every configured master (GET /api/v1/descriptors), merged; one master down is fine.</summary>
public static class MasterDescriptorFetcher
{
    public static Func<CancellationToken, Task<IReadOnlyList<JsonNode>>> For(HttpClient http, IEnumerable<string> masterUrls) => async ct =>
    {
        var all = new List<JsonNode>();
        foreach (var u in masterUrls.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct())
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(4000);
                var text = await http.GetStringAsync(u.TrimEnd('/') + MasterSigning.DescriptorsPath, cts.Token);
                if (text.Length > 4_000_000) continue;
                if (JsonNode.Parse(text)?["descriptors"] is JsonArray a) all.AddRange(a.Where(x => x != null).Take(1000).Select(x => x!.DeepClone()));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { }
        }
        return all;
    };
}
