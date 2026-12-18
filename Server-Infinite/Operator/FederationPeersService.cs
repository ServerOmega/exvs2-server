using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Operator;

public sealed record FederationPeerRow(string ServerId, string Name, string Url, bool Enabled);

/// <summary>
/// [2026-12-17 federated server manager] Add, remove, enable and disable the peers saved in Federation.Peers, from the
/// Federation page. Writes go through <see cref="ServerJsonStore.Update"/> (validated, backed up, in the change history).
/// Peers are read when the server starts, so a change applies after a restart. Master-list peers are automatic and are
/// not edited here. Admin work only, off the match path.
/// </summary>
public sealed class FederationPeersService
{
    private static readonly Regex IdRx = new("^srv1-[A-Za-z0-9_-]{8,120}$", RegexOptions.Compiled);
    private readonly ServerJsonStore _store;
    private readonly OperatorAuditLog? _audit;

    public FederationPeersService(ServerJsonStore store, OperatorAuditLog? audit = null) { _store = store; _audit = audit; }

    public List<FederationPeerRow> List()
    {
        var cfg = _store.ReadConfig();
        return cfg.Federation.Peers.Select(p => new FederationPeerRow(p.ServerId, p.Name, p.Url, p.Enabled)).ToList();
    }

    public (bool FederationEnabled, string IdentityKeyFile, bool MasterListPeers) Info()
    {
        var f = _store.ReadConfig().Federation;
        return (f.Enabled, f.IdentityKeyFile, f.MasterListPeers.Enabled);
    }

    public ManageResultShim Change(string who, string action, string serverId, string name, string url, string? ownId)
    {
        action = (action ?? "").Trim().ToLowerInvariant();
        serverId = (serverId ?? "").Trim();
        name = (name ?? "").Trim();
        url = (url ?? "").Trim().TrimEnd('/');
        if (action is not ("add" or "remove" or "enable" or "disable")) return new(false, "Unknown action.");
        if (!IdRx.IsMatch(serverId)) return new(false, "A server id looks like srv1- followed by letters and numbers.");
        if (ownId is not null && serverId == ownId) return new(false, "That's this server's own id.");
        if (name.Length > 60) return new(false, "The name can be at most 60 characters.");
        if (url.Length > 0)
        {
            if (url.Length > 200 || !Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http") || u.UserInfo.Length > 0)
                return new(false, "The address must look like https://host:port.");
        }
        string? problem = null;
        var w = _store.Update(root =>
        {
            var fed = ServerJsonStore.Obj(root, "Federation");
            var key = fed.Select(kv => kv.Key).FirstOrDefault(k => string.Equals(k, "Peers", StringComparison.OrdinalIgnoreCase)) ?? "Peers";
            if (fed[key] is not JsonArray arr) { arr = new JsonArray(); fed[key] = arr; }
            JsonObject? Find() => arr.OfType<JsonObject>().FirstOrDefault(o =>
                string.Equals(o.FirstOrDefault(kv => string.Equals(kv.Key, "ServerId", StringComparison.OrdinalIgnoreCase)).Value?.ToString(), serverId, StringComparison.Ordinal));
            var found = Find();
            switch (action)
            {
                case "add":
                    if (found is not null) { problem = "That server is already a peer."; return; }
                    if (arr.Count >= 64) { problem = "At most 64 peers can be saved."; return; }
                    arr.Add(new JsonObject { ["ServerId"] = serverId, ["Name"] = name, ["Url"] = url, ["Enabled"] = true });
                    break;
                case "remove":
                    if (found is null) { problem = "That server isn't a saved peer."; return; }
                    arr.Remove(found);
                    break;
                default:
                    if (found is null) { problem = "That server isn't a saved peer."; return; }
                    var ek = found.Select(kv => kv.Key).FirstOrDefault(k => string.Equals(k, "Enabled", StringComparison.OrdinalIgnoreCase)) ?? "Enabled";
                    found[ek] = action == "enable";
                    break;
            }
        });
        if (problem is not null) return new(false, problem);
        if (!w.Ok) return new(false, w.Error ?? "Couldn't write server.json.");
        _audit?.Add(who, "federation peer " + action, name.Length > 0 ? name : serverId, "");
        return new(true, "Saved. Peer changes apply after a restart. The other server must add this server too.");
    }

    public readonly record struct ManageResultShim(bool Ok, string Message);
}
