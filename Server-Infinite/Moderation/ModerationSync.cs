// Publishes this server's master-scope bans to trusted masters and to federation peers, and merges what they return.
// A peer speaks only for its own rows. Master-issued rows are relayed so a server that cannot reach that master right
// now still hears them; a relayed row is kept only when it carries that master's signature and this server pinned the
// master's key from the master's own GET /bans. Each issuer's higher sequence wins, and an unban is a higher sequence.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using Microsoft.Extensions.Options;
using ServerInfinite.MasterList;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Moderation;

public sealed class ModerationSync : BackgroundService
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly BanLog _log;
    private readonly Federation.FederationNode _node;
    private readonly IHttpClientFactory _http;
    private readonly IOptions<CardServerConfig> _cfg;
    private readonly string _baseDir;
    private readonly ILogger<ModerationSync> _logger;
    private int _soon;

    public ModerationSync(BanLog log, Federation.FederationNode node, IHttpClientFactory http, IOptions<CardServerConfig> cfg,
        string baseDir, ILogger<ModerationSync> logger)
    {
        _log = log;
        _node = node;
        _http = http;
        _cfg = cfg;
        _baseDir = baseDir;
        _logger = logger;
        node.BanOffer = Offer;
        node.BanAnswer = Answer;
    }

    public void Touch() => Interlocked.Exchange(ref _soon, 1);

    /// <summary>Body we send a peer: our own rows, plus master-issued rows we have already learned.</summary>
    public JsonObject Offer(string peerId)
    {
        var o = new JsonObject
        {
            ["records"] = ToArray(_log.ExportOwn()),
            ["relayed"] = ToArray(_log.ExportRelayedMasters()),
        };
        return o;
    }

    /// <summary>A signed peer call. Keep its own rows and any master-issued rows it relays, then answer with ours.</summary>
    public JsonObject Answer(string peerId, JsonObject body)
    {
        Take(peerId, body);
        return Offer(peerId);
    }

    private void Take(string peerId, JsonObject body)
    {
        var n = 0;
        n += _log.MergeAll(Parse(body["records"]).Where(r => _log.AcceptFromPeer(peerId, r, relayed: false)));
        n += _log.MergeAll(Parse(body["relayed"]).Where(r => _log.AcceptFromPeer(peerId, r, relayed: true)));
        if (n > 0) _logger.LogInformation("moderation: learned {Count} ban update(s) from a peer", n);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(3), ct); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            try { await PushMastersAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogDebug("moderation: master ban sync failed ({Type})", ex.GetType().Name); }
            var soon = Interlocked.Exchange(ref _soon, 0) == 1;
            try { await Task.Delay(TimeSpan.FromSeconds(soon ? 2 : 30), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task PushMastersAsync(CancellationToken ct)
    {
        var cfg = _cfg.Value.MasterServer;
        if (!cfg.Enabled) return;
        var own = _log.ExportOwn();
        var http = _http.CreateClient("master");
        foreach (var t in MasterPublisher.Targets(cfg))
        {
            if (MasterPublisher.ReadCredential(_baseDir, t.KeyFile, out var cred) is not null || cred is null) continue;
            var c = cred.Value;
            var url = t.Url.TrimEnd('/');
            try
            {
                using var pull = new HttpRequestMessage(HttpMethod.Get, url + MasterSigning.BansPath);
                using var got = await http.SendAsync(pull, ct);
                if (got.IsSuccessStatusCode)
                {
                    var text = await got.Content.ReadAsStringAsync(ct);
                    if (text.Length <= 512_000 && JsonNode.Parse(text) is JsonObject o)
                    {
                        // pin this master's signing key so its rows can be verified when a peer relays them
                        if (o["issuer"] is JsonValue iv && iv.TryGetValue<string>(out var issuer)
                            && o["key"] is JsonValue kv && kv.TryGetValue<string>(out var key))
                            _log.TrustMaster(issuer, key);
                        var n = _log.MergeAll(Parse(o["records"]));
                        if (n > 0) _logger.LogInformation("moderation: learned {Count} ban update(s) from a master", n);
                    }
                }
                if (own.Count == 0) continue;
                var body = JsonSerializer.SerializeToUtf8Bytes(new { records = own }, Json);
                var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var nonce = MasterSigning.NewNonce();
                using var post = new HttpRequestMessage(HttpMethod.Post, url + MasterSigning.BansPath);
                post.Content = new ByteArrayContent(body);
                post.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                post.Headers.TryAddWithoutValidation(MasterSigning.HeaderServer, c.Id);
                post.Headers.TryAddWithoutValidation(MasterSigning.HeaderTimestamp, ts.ToString(CultureInfo.InvariantCulture));
                post.Headers.TryAddWithoutValidation(MasterSigning.HeaderNonce, nonce);
                post.Headers.TryAddWithoutValidation(MasterSigning.HeaderSignature, MasterSigning.Sign(c.Key, "POST", MasterSigning.BansPath, ts, nonce, body));
                using var posted = await http.SendAsync(post, ct);
                if (!posted.IsSuccessStatusCode)
                    _logger.LogDebug("moderation: master did not take the ban list ({Status})", (int)posted.StatusCode);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                if (ct.IsCancellationRequested) throw;
            }
        }
    }

    private static JsonArray ToArray(List<BanRecord> rows)
    {
        var a = new JsonArray();
        foreach (var r in rows) a.Add(JsonSerializer.SerializeToNode(r, Json));
        return a;
    }

    public static IEnumerable<BanRecord> Parse(JsonNode? node)
    {
        if (node is not JsonArray a) yield break;
        foreach (var item in a.Take(BanLog.MaxRecords))
        {
            BanRecord? row;
            try { row = item.Deserialize<BanRecord>(Json); }
            catch (JsonException) { continue; }
            if (row is not null) yield return row;
        }
    }
}
