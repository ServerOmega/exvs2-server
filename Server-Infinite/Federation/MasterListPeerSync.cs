// [2026-12-13 master-list peers] Opt-in automatic peering (and shared-friends trust) with the servers on trusted master lists.
// docs/FEDERATION.md "Auto peering from a master list". No master URL is built in: operators list their own in server.json.
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Federation;

public sealed class MasterListPeerSync
{
    public const int MaxRows = 500;
    public const int MaxBytes = 4_000_000;
    private readonly FederationNode _node;
    private readonly MasterListPeersConfigurations _o;
    private readonly Func<string, CancellationToken, Task<string>> _get;
    private readonly Action<string>? _log;
    private readonly string? _selfEndpoint;
    public IReadOnlyList<string> Urls { get; }
    public int Polls, Failures;
    /// <summary>null = no poll yet.</summary>
    public bool? LastPollOk { get; private set; }

    public MasterListPeerSync(FederationNode node, MasterListPeersConfigurations o, IEnumerable<string> urls,
        Func<string, CancellationToken, Task<string>> get, Action<string>? log = null, string? selfEndpoint = null)
    {
        _node = node; _o = o; _get = get; _log = log;
        _selfEndpoint = Norm(selfEndpoint);
        var ok = new List<string>();
        foreach (var u in urls.Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (ValidUrl(u, o.AllowHttp) is { } v) { if (!ok.Contains(v, StringComparer.OrdinalIgnoreCase)) ok.Add(v); }
            else _log?.Invoke($"federation: master list URL ignored (needs https, no credentials/query; http only with MasterListPeers.AllowHttp): {Mask(u)}");
        }
        Urls = ok;
    }

    /// <summary>A federation id: "srv1-" and URL-safe characters only.</summary>
    public static bool IsFedId(string? s) =>
        s is { Length: > 5 and <= 80 } && s.StartsWith("srv1-", StringComparison.Ordinal) && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>A master base URL: absolute https (or http when allowed), no user info, query or fragment. Trailing slash removed.</summary>
    public static string? ValidUrl(string? raw, bool allowHttp)
    {
        if (!Uri.TryCreate(raw?.Trim(), UriKind.Absolute, out var u)) return null;
        if (u.Scheme != Uri.UriSchemeHttps && !(allowHttp && u.Scheme == Uri.UriSchemeHttp)) return null;
        if (u.UserInfo.Length > 0 || u.Query.Length > 0 || u.Fragment.Length > 0) return null;
        return u.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    private static string? Norm(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Path).TrimEnd('/').ToLowerInvariant() : null;

    private static string Mask(string u) => Uri.TryCreate(u, UriKind.Absolute, out var x) ? x.Scheme + "://..." : "(not a URL)";

    /// <summary>One poll of every trusted master. True when at least one master answered. Never drops peers on a failure.</summary>
    public async Task<bool> PollAsync(CancellationToken ct)
    {
        Polls++;
        var entries = new List<FederationNode.MasterListEntry>();
        var descriptors = new List<JsonNode>();
        var complete = Urls.Count > 0;
        var answered = 0;
        var exclude = new HashSet<string>(_o.ExcludeServerIds.Select(x => (x ?? "").Trim()), StringComparer.Ordinal);
        foreach (var url in Urls)
        {
            try
            {
                var rows = Parse(await _get(url + MasterSigning.ListPath + "?limit=" + MaxRows, ct))?["servers"] as JsonArray
                    ?? throw new InvalidDataException("no server list");
                var fromThis = new List<FederationNode.MasterListEntry>();
                var claims = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                foreach (var r in rows.OfType<JsonObject>().Take(MaxRows))
                {
                    var listId = (string?)r["id"] ?? "";
                    var fedId = (string?)r["fedId"];
                    var endpoint = (string?)r["endpoint"] ?? "";
                    if (!IsFedId(fedId) || fedId == _node.SelfId) continue;
                    if (exclude.Contains(fedId!) || exclude.Contains(listId)) continue;
                    if ((string?)r["relayedBy"] is { Length: > 0 } && !_o.IncludeRelayed) continue;
                    // [2026-12-13 fed sim] "verified" gates ADDING a peer. A peer we already have stays while its row is listed: the master's
                    // /status check can land in the seconds a server restarts (a deploy) and leave the row unverified until its next check
                    // (VerifyEverySeconds, 5 min by default), which dropped the restarted server from every auto peer mid-rollout.
                    if (_o.RequireVerified && (bool?)r["verified"] != true && !_node.Peers.Any(p => p.ServerId == fedId && p.Descriptor != null)) continue;
                    if (_selfEndpoint != null && Norm(endpoint) == _selfEndpoint) continue;
                    string? host = null;
                    if (_o.RequireSameHost)
                    {
                        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var eu) || eu.Host.Length == 0) continue;
                        host = eu.Host;
                    }
                    if (!claims.TryGetValue(fedId!, out var by)) claims[fedId!] = by = new HashSet<string>(StringComparer.Ordinal);
                    by.Add(listId);
                    fromThis.Add(new FederationNode.MasterListEntry(fedId!, Clean((string?)r["name"]), endpoint, host));
                }
                // a federation id that two list rows claim can't be trusted for either of them
                entries.AddRange(fromThis.Where(e => claims[e.ServerId].Count == 1));
                if (Parse(await _get(url + MasterSigning.DescriptorsPath, ct))?["descriptors"] is JsonArray ds)
                    descriptors.AddRange(ds.Where(d => d is JsonObject).Take(2000).Select(d => d!.DeepClone()));
                answered++;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException or InvalidOperationException or FormatException)
            {
                if (ct.IsCancellationRequested) throw;
                complete = false;
            }
        }
        if (answered == 0)
        {
            Failures++;
            if (LastPollOk != false)
                _log?.Invoke($"federation: master list poll failed; keeping the {_node.Peers.Count(p => p.Auto)} auto peer(s) we have until a poll works");
            LastPollOk = false;
            return false;
        }
        if (LastPollOk == false) _log?.Invoke("federation: master list poll works again");
        LastPollOk = true;
        // the same server on two masters: one entry (a host disagreement between masters = not trusted)
        var merged = entries.GroupBy(e => e.ServerId, StringComparer.Ordinal)
            .Where(g => g.Select(e => e.Host ?? "").Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
            .Select(g => g.First()).ToList();
        _node.ApplyMasterList(merged, complete);
        var ids = new HashSet<string>(merged.Select(e => e.ServerId), StringComparer.Ordinal);
        foreach (var d in descriptors)
            if ((string?)d["serverId"] is { } id && ids.Contains(id))
                _node.OfferDescriptor(d, "master list");   // self-signed: verified, and its id (hash of its key) is the one the list pins
        return true;
    }

    private static JsonNode? Parse(string text)
    {
        if (text.Length > MaxBytes) throw new InvalidDataException("too large");
        return JsonNode.Parse(text);
    }

    private static string Clean(string? s) => new string((s ?? "").Where(c => !char.IsControl(c)).Take(48).ToArray()).Trim();
}

