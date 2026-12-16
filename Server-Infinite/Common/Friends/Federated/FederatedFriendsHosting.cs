using System.Text.Json.Nodes;
using ServerInfinite.Federation;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Common.Friends.Federated;

/// <summary>[2026-12-14] <see cref="IFriendsPeers"/> over the signed federation node (POST /fed/v1/friends/{op}).</summary>
public sealed class NodeFriendsPeers : IFriendsPeers
{
    private readonly FederationNode _node;
    public NodeFriendsPeers(FederationNode node) => _node = node;
    public string SelfId => _node.SelfId;
    public string NameOf(string serverId) => _node.NameOf(serverId);
    public IReadOnlyList<string> FriendPeerIds() => _node.FriendPeerIds();
    public bool IsFriendPeer(string serverId) => _node.IsFriendPeer(serverId);

    public async Task<JsonObject?> CallAsync(string serverId, string op, JsonObject body, CancellationToken ct)
    {
        var (_, reply, _) = await _node.CallPeerAsync(serverId, "/friends/" + op, body, ct);
        return reply as JsonObject;
    }
}

/// <summary>[2026-12-14] Runs <see cref="FederatedFriends.TickAsync"/> every few seconds (outbox, sync, presence).</summary>
public sealed class FederatedFriendsWorker : Microsoft.Extensions.Hosting.BackgroundService
{
    private readonly FederatedFriends? _fed;
    private readonly ILogger<FederatedFriendsWorker> _log;

    public FederatedFriendsWorker(IServiceProvider sp, ILogger<FederatedFriendsWorker> log)
    {
        _fed = sp.GetService<FederatedFriendsHolder>()?.Value;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (_fed is null || !_fed.Enabled) return;
        while (!ct.IsCancellationRequested)
        {
            try { await _fed.TickAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { _log.LogWarning("Federated friends tick failed ({Failure}).", ex.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { return; }
        }
    }
}

public static class FederatedFriendsSetup
{
    /// <summary>Builds the federated friends layer when Friends.Federated.Enabled (null otherwise). When Friends.Shared is
    /// on too, shared mode wins: this logs a warning and returns null (peer-to-peer friends are on by default since
    /// 0.7.3, so an existing shared-mode server must keep starting).</summary>
    public static FederatedFriends? Create(IServiceProvider sp)
    {
        var cfg = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<CardServerConfig>>().Value;
        var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("FederatedFriends");
        if (FederatedFriendsConfigurations.Conflict(cfg) is { } conflict)
        {
            log.LogWarning("{Conflict}", conflict);
            return null;
        }
        var f = cfg.Friends.Federated;
        if (!cfg.Friends.Enabled || !f.Enabled) return null;
        if (!cfg.Federation.Enabled)
        {
            log.LogWarning("Friends.Federated.Enabled is on but Federation.Enabled is off; cross-server friends stay off.");
            return null;
        }
        var node = sp.GetRequiredService<FederationNode>();
        var fed = new FederatedFriends(f, sp.GetRequiredService<ServerInfinite.Matchmaking.FriendStore>(), new NodeFriendsPeers(node),
            string.IsNullOrWhiteSpace(f.StateFile) ? "friends_federated.json" : f.StateFile)
        {
            Log = m => log.LogInformation("{Message}", m),
            BindingOf = sp.GetRequiredService<ServerInfinite.Matchmaking.TagKeyStore>().BindingOf,
        };
        var presence = sp.GetRequiredService<ServerInfinite.Matchmaking.PlayerPresenceStore>();
        fed.CardInHere = pilot => presence.CardIn(pilot, System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency) == true;
        node.FriendsHandler = fed.HandleAsync;
        node.FriendsCap = true;
        log.LogInformation("Federated friends on (presence {Presence}).", f.Presence ? "on" : "off");
        return fed;
    }
}

/// <summary>DI holder (the layer is null when off).</summary>
public sealed record FederatedFriendsHolder(FederatedFriends? Value);
