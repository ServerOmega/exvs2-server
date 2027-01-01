using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Common.Friends.Federated;

/// <summary>[2026-12-14] The federation peers the friends layer talks to. <see cref="NodeFriendsPeers"/> wraps the real
/// signed federation node; tests plug in an in-memory network.</summary>
public interface IFriendsPeers
{
    string SelfId { get; }
    string NameOf(string serverId);
    IReadOnlyList<string> FriendPeerIds();
    bool IsFriendPeer(string serverId);
    /// <summary>Signed call to a peer's /fed/v1/friends/{op}. Null = no answer (down, timeout, not a peer).
    /// An answer with an "error" field is still returned.</summary>
    Task<JsonObject?> CallAsync(string serverId, string op, JsonObject body, CancellationToken ct);
}

/// <summary>A player's card proof kept with the request it signed, so another server can check it.</summary>
public sealed record ProofBundle(string Method, string Path, string BodyB64, string Item)
{
    public byte[] Body => Convert.FromBase64String(BodyB64);

    public JsonObject ToJson() => new() { ["method"] = Method, ["path"] = Path, ["body"] = BodyB64, ["item"] = Item };

    public static ProofBundle? From(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        var m = (string?)o["method"]; var p = (string?)o["path"]; var b = (string?)o["body"]; var i = (string?)o["item"];
        if (m is null || p is null || b is null || i is null || b.Length > 64 * 1024 || i.Length > 600 || p.Length > 200) return null;
        try { _ = Convert.FromBase64String(b); } catch (FormatException) { return null; }
        return new ProofBundle(m, p, b, i);
    }

    public static ProofBundle Of(string method, string path, byte[] body, string item) =>
        new(method.ToUpperInvariant(), PilotProof.TagPath(path), Convert.ToBase64String(body), item);

    /// <summary>The single proof item for <paramref name="pilot"/> in a request header (several are comma-separated).</summary>
    public static string? ItemFor(string? header, uint pilot)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        var want = "v1." + pilot.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".";
        return header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(i => i.StartsWith(want, StringComparison.Ordinal));
    }

    /// <summary>Checks the signature. Freshness and replay are the caller's job.</summary>
    public bool Verify(out uint pilot, out string passId, out long unix, out string nonce)
    {
        pilot = 0; passId = ""; unix = 0; nonce = "";
        var parts = Item.Split('.');
        if (parts.Length != 6 || !long.TryParse(parts[3], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out unix)) return false;
        byte[] body;
        try { body = Body; } catch (FormatException) { return false; }
        var c = PilotProof.CheckOne(Item, Method, Path, PilotProof.BodyHash(body), DateTimeOffset.FromUnixTimeSeconds(unix), 1, new NonceCache(4), out _);
        if (c is null) return false;
        pilot = c.PilotId; passId = c.PassId; nonce = parts[4];
        return true;
    }

    public JsonObject? BodyJson()
    {
        try { return JsonNode.Parse(Body) as JsonObject; } catch (Exception) { return null; }
    }
}

/// <summary>Where a player's friends list lives. Explicit = the player signed "my home is X" (POST /tag/friends/home);
/// implicit = the first friends call the player's card signed at X (only trusted from X itself).</summary>
public sealed class HomeRecord
{
    public uint Pilot { get; set; }
    public string Server { get; set; } = "";
    public string Card { get; set; } = "";
    public long Seq { get; set; }
    public bool Explicit { get; set; }
    public ProofBundle? Proof { get; set; }
    /// <summary>Set on the old home after a move: the player's list now lives at the record's server.</summary>
    public string? MovedTo { get; set; }
    /// <summary>Implicit claims made while some peers didn't answer are checked again later.</summary>
    public bool Checked { get; set; } = true;
    public long LearnedAt { get; set; }

    public JsonObject ToJson() => new()
    {
        ["pilot"] = Pilot, ["server"] = Server, ["card"] = Card, ["seq"] = Seq, ["explicit"] = Explicit, ["proof"] = Proof?.ToJson(),
    };

    public static HomeRecord? From(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        try
        {
            var r = new HomeRecord
            {
                Pilot = (uint?)o["pilot"] ?? 0, Server = (string?)o["server"] ?? "", Card = (string?)o["card"] ?? "",
                Seq = (long?)o["seq"] ?? 0, Explicit = (bool?)o["explicit"] ?? false, Proof = ProofBundle.From(o["proof"]),
            };
            return r.Pilot == 0 || r.Server.Length == 0 || r.Server.Length > 128 || r.Proof is null ? null : r;
        }
        catch (Exception) { return null; }
    }

    /// <summary>Self-check: the card signed this record. For implicit records the server is not signed, so the caller
    /// must also know the record came from that server.</summary>
    public bool Valid()
    {
        if (Proof is null || !Proof.Verify(out var pilot, out var pass, out var unix, out _)) return false;
        if (pilot != Pilot || pass != Card || unix != Seq) return false;
        if (!Explicit) return Proof.Path.StartsWith("/tag/friends", StringComparison.OrdinalIgnoreCase);
        if (Proof.Method != "POST" || !string.Equals(Proof.Path, "/tag/friends/home", StringComparison.OrdinalIgnoreCase)) return false;
        var b = Proof.BodyJson();
        return b != null && U(b["pilotId"]) == Pilot && (string?)b["serverId"] == Server;
    }

    /// <summary>Explicit beats implicit; newer explicit wins; the earliest implicit claim wins (ties: lower server id).</summary>
    public bool Beats(HomeRecord o)
    {
        if (Explicit != o.Explicit) return Explicit;
        if (Explicit) return Seq > o.Seq || (Seq == o.Seq && string.CompareOrdinal(Server, o.Server) < 0);
        return Seq < o.Seq || (Seq == o.Seq && string.CompareOrdinal(Server, o.Server) < 0);
    }

    internal static uint U(JsonNode? n)
    {
        try { return n is null ? 0 : n.GetValueKind() == JsonValueKind.String ? uint.Parse((string)n!, System.Globalization.CultureInfo.InvariantCulture) : (uint)n; }
        catch (Exception) { return 0; }
    }
}

/// <summary>One cross-server pair, kept at the local player's home. Phases: sent (our request is out), incoming (their
/// request is here), accepting (we accepted, waiting for their home), prepared (they accepted, we said yes, waiting for
/// their confirm), friends, failed.</summary>
public sealed class FedLink
{
    public uint Local { get; set; }
    public uint Remote { get; set; }
    public string Phase { get; set; } = "sent";
    public string? Server { get; set; }
    public ProofBundle? Consent { get; set; }
    public long Updated { get; set; }
}

public sealed class OutOp
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "";
    public uint From { get; set; }
    public uint To { get; set; }
    public string? Name { get; set; }
    public ProofBundle? Proof { get; set; }
    public int Attempts { get; set; }
    public long Next { get; set; }
    public long Expires { get; set; }
    public string? LastError { get; set; }
    public string? LastServer { get; set; }
}

public sealed class FederatedFriendsState
{
    public int Version { get; set; } = 1;
    public Dictionary<uint, HomeRecord> Homes { get; set; } = new();
    public Dictionary<uint, HomeRecord> Known { get; set; } = new();
    public Dictionary<string, FedLink> Links { get; set; } = new();
    public List<OutOp> Outbox { get; set; } = new();
    /// <summary>passId|nonce -> "opId|expires": a forwarded card proof is good for one operation only.</summary>
    public Dictionary<string, string> UsedProofs { get; set; } = new();
    public List<uint> LegacyPending { get; set; } = new();
    public Dictionary<string, long> LastSync { get; set; } = new();
    /// <summary>Players who moved here while their old home didn't answer: pilot -> old home, retried until it hands over.</summary>
    public Dictionary<uint, string> PendingHandover { get; set; } = new();
    /// <summary>Friends this player dropped after a move without handover, so a later merge can't resurrect them.</summary>
    public Dictionary<uint, HashSet<uint>> RemovedWhileAway { get; set; } = new();
}

/// <summary>
/// [2026-12-14] Peer-to-peer federated friends (docs/FEDERATED-FRIENDS.md). Every eligible player has one friends home:
/// the server their card picked. Their list lives there in the normal <see cref="FriendStore"/>; a pair across two homes
/// becomes friends only after both homes confirm (accept, prepared, confirm). Every cross-server operation carries the
/// player's own card proof, so a peer can't invent consent. Delivery is a durable outbox with backoff; peers that were
/// apart compare their cross-server pairs when they meet again.
/// </summary>
public sealed class FederatedFriends
{
    public const int OnlineSeenSeconds = 90;
    private static readonly long[] Backoff = { 15, 60, 300, 1800, 7200, 21600 };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    private readonly FederatedFriendsConfigurations _cfg;
    private readonly FriendStore _store;
    private readonly IFriendsPeers _peers;
    private readonly string? _path;
    private readonly object _gate = new();
    private FederatedFriendsState _st = new();
    private readonly Dictionary<uint, long> _lastSeen = new();
    private readonly Dictionary<uint, (string State, long At)> _presence = new();
    private readonly HashSet<uint> _presenceWanted = new();
    private readonly HashSet<uint> _seenOut = new();
    private readonly Dictionary<string, long> _peerFailedAt = new();
    private readonly Dictionary<string, Queue<long>> _peerRequests = new();
    private readonly Dictionary<uint, Queue<long>> _senderRequests = new();
    private readonly Dictionary<string, Queue<long>> _peerLocates = new();
    private readonly Dictionary<string, long> _peerPresenceAt = new();

    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
    /// <summary>true = the player's card is in a cabinet here (presence store).</summary>
    public Func<uint, bool>? CardInHere { get; set; }
    /// <summary>Card pass id this server's key store bound to a pilot, if any.</summary>
    public Func<uint, string?>? BindingOf { get; set; }
    public Action<string>? Log { get; set; }

    public FederatedFriends(FederatedFriendsConfigurations cfg, FriendStore store, IFriendsPeers peers, string? statePath = null)
    {
        _cfg = cfg; _store = store; _peers = peers; _path = statePath;
        Load();
        store.Decorate = Decorate;
    }

    public bool Enabled => _cfg.Enabled;
    public string SelfId => _peers.SelfId;
    private long Unix => Now().ToUnixTimeSeconds();

    // ------------------------------------------------------------------ eligibility and homes

    /// <summary>Cross-server friends are for prefixed wire ids outside the excluded (legacy, test, cab-side) blocks.</summary>
    public bool Eligible(uint pilot) => pilot >= PilotId.Block && !_cfg.ExcludedBlocks.Contains((int)(pilot / PilotId.Block));

    /// <summary>The home we know for a pilot: our id, another server's id, or null (not known yet).</summary>
    public string? KnownHome(uint pilot)
    {
        lock (_gate)
        {
            if (_st.Homes.TryGetValue(pilot, out var h)) return h.MovedTo ?? SelfId;
            return _st.Known.TryGetValue(pilot, out var k) ? k.Server : null;
        }
    }

    public bool HomedHere(uint pilot)
    {
        lock (_gate) return _st.Homes.TryGetValue(pilot, out var h) && h.MovedTo is null;
    }

    public HomeRecord? RecordOf(uint pilot)
    {
        lock (_gate) return _st.Homes.TryGetValue(pilot, out var h) ? h : _st.Known.GetValueOrDefault(pilot);
    }

    private string? CardKnown(uint pilot)
    {
        lock (_gate)
        {
            if (_st.Homes.TryGetValue(pilot, out var h)) return h.Card;
            if (_st.Known.TryGetValue(pilot, out var k)) return k.Card;
        }
        return BindingOf?.Invoke(pilot);
    }

    /// <summary>Find a pilot's home: cache first, then ask every friends peer (locate). Null = nobody claims the pilot.</summary>
    public async Task<string?> ResolveAsync(uint pilot, CancellationToken ct = default, bool fresh = false)
    {
        if (Cached(pilot, fresh) is { } c) return c;
        var (best, _) = await LocateAsync(pilot, ct);
        if (best is null) return KnownHome(pilot);
        Learn(best);
        return KnownHome(pilot);
    }

    /// <summary>Our own home (always), else a recent enough record. Moved pointers count as cache: a player may move again.</summary>
    private string? Cached(uint pilot, bool fresh)
    {
        lock (_gate)
        {
            if (_st.Homes.TryGetValue(pilot, out var h))
            {
                if (h.MovedTo is null) return SelfId;
                if (!fresh && Unix - h.LearnedAt < _cfg.LocateCacheSeconds) return h.MovedTo;
                return null;
            }
            if (!fresh && _st.Known.TryGetValue(pilot, out var k) && Unix - k.LearnedAt < _cfg.LocateCacheSeconds) return k.Server;
        }
        return null;
    }

    private async Task<(HomeRecord? Best, bool AllAnswered)> LocateAsync(uint pilot, CancellationToken ct)
    {
        HomeRecord? best = null;
        var all = true;
        var ids = _peers.FriendPeerIds();
        var calls = ids.Select(async id => (id, r: await CallAsync(id, "locate", new JsonObject { ["pilots"] = new JsonArray(pilot) }, ct))).ToList();
        foreach (var (id, r) in await Task.WhenAll(calls))
        {
            if (r is null) { all = false; continue; }
            if (r["homes"] is not JsonArray arr) continue;
            foreach (var n in arr)
            {
                var rec = HomeRecord.From(n);
                if (rec is null || rec.Pilot != pilot || !Acceptable(rec, id)) continue;
                if (best is null || rec.Beats(best)) best = rec;
            }
        }
        return (best, all);
    }

    /// <summary>A record is usable when the card signed it, the card matches what we know for the pilot, and (implicit)
    /// it came from its own server.</summary>
    private bool Acceptable(HomeRecord rec, string from)
    {
        if (!rec.Valid()) return false;
        if (!rec.Explicit && rec.Server != from) return false;
        var card = CardKnown(rec.Pilot);
        return card is null || card == rec.Card;
    }

    private void Learn(HomeRecord rec)
    {
        lock (_gate)
        {
            rec.LearnedAt = Unix;
            if (_st.Homes.TryGetValue(rec.Pilot, out var mine))
            {
                if (rec.Server == SelfId || (!rec.Beats(mine) && !(mine.MovedTo is not null && rec.Server == mine.MovedTo))) { mine.LearnedAt = Unix; return; }
                    if (mine.MovedTo is null && !mine.Explicit) YieldLocked(mine, rec);   // our implicit claim lost
                else if (mine.MovedTo is not null) _st.Homes[rec.Pilot] = Moved(rec);
                foreach (var l in _st.Links.Values.Where(l => l.Remote == rec.Pilot)) l.Server = rec.Server;
                Persist();
                return;
            }
            if (_st.Known.TryGetValue(rec.Pilot, out var k) && k.Beats(rec) && k.Server != rec.Server) return;
            _st.Known[rec.Pilot] = rec;
            foreach (var l in _st.Links.Values.Where(l => l.Remote == rec.Pilot)) l.Server = rec.Server;
            Persist();
        }
    }

    private static HomeRecord Moved(HomeRecord rec) => new()
    {
        Pilot = rec.Pilot, Server = rec.Server, Card = rec.Card, Seq = rec.Seq, Explicit = rec.Explicit, Proof = rec.Proof, MovedTo = rec.Server, LearnedAt = rec.LearnedAt,
    };

    /// <summary>Our implicit claim lost to a better record elsewhere: hand our accepted friendships and blocks to the winner.</summary>
    private void YieldLocked(HomeRecord mine, HomeRecord winner)
    {
        _st.Homes[mine.Pilot] = Moved(winner);
        Enqueue(new OutOp { Kind = "merge", From = mine.Pilot, To = mine.Pilot, LastServer = winner.Server }, _cfg.OpExpiryDays);
        Log?.Invoke($"federated friends: pilot {mine.Pilot} home settled on {_peers.NameOf(winner.Server)}; merging");
    }

    /// <summary>First friends call from an eligible player nobody homes yet: this server becomes the home (implicit).</summary>
    public void ClaimImplicit(uint pilot, string card, ProofBundle proof, bool allPeersAnswered)
    {
        if (!proof.Verify(out var p, out var pass, out var unix, out _) || p != pilot || pass != card) return;
        lock (_gate)
        {
            if (_st.Homes.ContainsKey(pilot)) return;
            _st.Homes[pilot] = new HomeRecord { Pilot = pilot, Server = SelfId, Card = card, Seq = unix, Explicit = false, Proof = proof, Checked = allPeersAnswered, LearnedAt = Unix };
            _st.Known.Remove(pilot);
            AdoptLocalLinksLocked(pilot);
            if (!_st.LegacyPending.Contains(pilot)) _st.LegacyPending.Add(pilot);
            Persist();
        }
    }

    /// <summary>Use the home if known; otherwise claim it here. Returns the home server id.</summary>
    public async Task<string> HomeForAsync(uint pilot, string card, ProofBundle proof, CancellationToken ct = default)
    {
        if (Cached(pilot, false) is { } h) return h;
        var (best, all) = await LocateAsync(pilot, ct);
        if (best != null) { Learn(best); return KnownHome(pilot) ?? best.Server; }
        if (KnownHome(pilot) is { } stale) return stale;   // nobody answered with a record, keep what we knew
        ClaimImplicit(pilot, card, proof, all);
        return KnownHome(pilot) ?? SelfId;
    }

    /// <summary>Friendships this server already had for a new home pilot (before federation) whose other side lives
    /// elsewhere become cross-server friendships.</summary>
    private void AdoptLocalLinksLocked(uint pilot)
    {
        foreach (var (other, state, _) in _store.LinksOf(pilot))
        {
            if (!Eligible(other) || _st.Homes.TryGetValue(other, out var oh) && oh.MovedTo is null) continue;
            if (state != FriendLinkState.Friends) continue;
            var key = Key(pilot, other);
            if (!_st.Links.ContainsKey(key))
                _st.Links[key] = new FedLink { Local = pilot, Remote = other, Phase = "friends", Server = _st.Known.GetValueOrDefault(other)?.Server, Updated = Unix };
        }
    }

    // ------------------------------------------------------------------ player actions at the home

    /// <summary>Runs a friends call for a player homed here. <paramref name="args"/> is the request body (or query for reads).</summary>
    public async Task<(int Status, object Body)> ExecuteAsync(string kind, uint pilot, JsonObject args, ProofBundle proof, CancellationToken ct = default)
    {
        if (!HomedHere(pilot)) return (409, new { ok = false, error = "friends-home-moved", home = KnownHome(pilot) });
        NoteSeen(pilot);
        switch (kind)
        {
            case "list":
            {
                var q = new FriendQuery
                {
                    Tab = (string?)args["tab"] ?? "", Q = (string?)args["q"], Sort = (string?)args["sort"] ?? "", Dir = (string?)args["dir"],
                    Page = (int?)args["page"] ?? 1, PageSize = (int?)args["pageSize"] ?? 25,
                };
                return (200, _store.List(pilot, q));
            }
            case "blocked":
                return (200, _store.BlockedIds(pilot, Math.Clamp((int?)args["max"] ?? 100, 0, 1000)));
            case "played":
                return (200, new { ok = true, updated = _store.RecordPlayed(pilot, Ids(args["others"])) });
            case "request":
            {
                var to = HomeRecord.U(args["toPilotId"]);
                var name = (string?)args["fromName"];
                var src = (string?)args["source"] == "web" ? "web" : "game";
                if (to == 0 || to == pilot) return (200, _store.Request(pilot, name, to, src));
                if (!await IsRemoteAsync(to, ct)) return (200, _store.Request(pilot, name, to, src));
                return (200, SendRequest(pilot, name, to, src, proof));
            }
            case "accept": case "decline": case "remove": case "block": case "unblock":
            {
                var name = (string?)args["name"];
                var del = (bool?)args["deleteTagTeams"] ?? false;
                var src = (string?)args["source"] == "web" ? "web" : "game";
                var results = new List<FriendOutcome>();
                foreach (var o in FriendLimits.CleanIds(Ids(args["others"])))
                {
                    var remote = kind != "unblock" && await IsRemoteAsync(o, ct);
                    var outcome = kind switch
                    {
                        "accept" => remote ? AcceptRemote(pilot, name, o, proof) : _store.Accept(pilot, name, o),
                        "decline" => remote ? Withdraw(pilot, o, proof, () => _store.Decline(pilot, o)) : _store.Decline(pilot, o),
                        "remove" => remote ? Withdraw(pilot, o, proof, () => _store.Remove(pilot, o, del)) : _store.Remove(pilot, o, del),
                        "block" => remote ? Withdraw(pilot, o, proof, () => _store.Block(pilot, o, src, del)) : _store.Block(pilot, o, src, del),
                        _ => _store.Unblock(pilot, o),
                    };
                    if (kind is "decline" or "remove" or "block" && outcome.Ok) NoteRemovedWhileAway(pilot, o);
                    if (kind == "accept" && outcome.Ok) ClearRemovedWhileAway(pilot, o);
                    results.Add(outcome);
                }
                return (200, new { ok = true, results });
            }
        }
        return (404, new { ok = false, error = "unknown" });
    }

    private static uint[] Ids(JsonNode? n) => n is JsonArray a ? a.Select(HomeRecord.U).Where(x => x != 0).Take(FriendLimits.MaxBulk).ToArray() : Array.Empty<uint>();

    /// <summary>True when <paramref name="other"/> lives on another server (or can't be found yet but isn't known here).</summary>
    private async Task<bool> IsRemoteAsync(uint other, CancellationToken ct)
    {
        if (!Eligible(other)) return false;
        lock (_gate) if (_st.Links.Values.Any(l => l.Remote == other)) return true;
        var h = await ResolveAsync(other, ct);
        if (h is null) return BindingOf?.Invoke(other) is null;   // nobody homes them yet: if their card is bound here they're local
        return h != SelfId;
    }

    private FriendOutcome SendRequest(uint from, string? name, uint to, string src, ProofBundle proof)
    {
        var o = new FriendOutcome { PilotId = to };
        var info = _store.LinkInfo(from, to);
        if (info is { State: FriendLinkState.Friends }) { o.Result = FriendResult.AlreadyFriends; return o; }
        if (info is { } i && i.RequestedBy == to) return AcceptRemote(from, name, to, proof);   // they asked first: this is a yes
        if (info is not null) { o.Result = FriendResult.AlreadyPending; return o; }
        if (_store.IsBlocked(to, from)) { o.Result = FriendResult.Sent; return o; }
        lock (_gate)
            if (!Take(_senderRequests, from, _cfg.MaxNewRequestsPerSenderPerHour, 3600)) { o.Result = FriendResult.RefusedLimit; return o; }
        o.Result = _store.AddOutgoing(from, name, to, src);
        if (o.Result != FriendResult.Sent) return o;
        lock (_gate)
        {
            _st.Links[Key(from, to)] = new FedLink { Local = from, Remote = to, Phase = "sent", Server = KnownHome(to), Consent = proof, Updated = Unix };
            Enqueue(new OutOp { Kind = "request", From = from, To = to, Name = name, Proof = proof }, _cfg.RequestExpiryDays);
        }
        return o;
    }

    private FriendOutcome AcceptRemote(uint by, string? name, uint other, ProofBundle proof)
    {
        var o = new FriendOutcome { PilotId = other };
        var info = _store.LinkInfo(by, other);
        if (info is null) { o.Result = FriendResult.NotFound; return o; }
        if (info.Value.State == FriendLinkState.Friends) { o.Result = FriendResult.AlreadyFriends; return o; }
        if (info.Value.RequestedBy == by) { o.Result = FriendResult.AlreadyPending; return o; }
        _store.NoteName(by, name);
        lock (_gate)
        {
            var key = Key(by, other);
            var l = _st.Links.GetValueOrDefault(key) ?? new FedLink { Local = by, Remote = other };
            l.Phase = "accepting"; l.Consent = proof; l.Updated = Unix; l.Server ??= KnownHome(other);
            _st.Links[key] = l;
            DropOpsLocked(by, other);
            Enqueue(new OutOp { Kind = "accept", From = by, To = other, Name = name, Proof = proof }, _cfg.OpExpiryDays);
        }
        o.Result = FriendResult.Accepted;   // the row shows "confirming" until both homes confirm
        return o;
    }

    private FriendOutcome Withdraw(uint by, uint other, ProofBundle proof, Func<FriendOutcome> local)
    {
        var had = _store.LinkInfo(by, other) is not null;
        var r = local();
        lock (_gate)
        {
            _st.Links.Remove(Key(by, other));
            DropOpsLocked(by, other);
            if (had) Enqueue(new OutOp { Kind = "remove", From = by, To = other, Proof = proof }, _cfg.OpExpiryDays);
            Persist();
        }
        return r;
    }

    /// <summary>POST /tag/friends/home at the server the player wants as home: takes the list over from the old home.</summary>
    public async Task<(int Status, object Body)> SetHomeAsync(uint pilot, ProofBundle proof, CancellationToken ct = default)
    {
        if (!proof.Verify(out var p, out var card, out var unix, out _) || p != pilot) return (403, new { ok = false, error = "friends-proof-required" });
        var body = proof.BodyJson();
        if ((string?)body?["serverId"] != SelfId) return (400, new { ok = false, error = "friends-home-other-server", serverId = SelfId });
        var rec = new HomeRecord { Pilot = pilot, Server = SelfId, Card = card, Seq = unix, Explicit = true, Proof = proof, LearnedAt = Unix };
        if (!rec.Valid()) return (400, new { ok = false, error = "friends-home-invalid" });
        if (CardKnown(pilot) is { } known && known != card) return (403, new { ok = false, error = "friends-card-mismatch" });
        lock (_gate)
        {
            if (_st.Homes.TryGetValue(pilot, out var cur) && cur.MovedTo is null)
            {
                if (!cur.Explicit || rec.Seq > cur.Seq) { _st.Homes[pilot] = rec; Persist(); }
                return (200, new { ok = true, home = SelfId, name = _peers.NameOf(SelfId), moved = false });
            }
        }
        var old = await ResolveAsync(pilot, ct, fresh: true);
        var merged = 0;
        var deferred = false;
        if (old is not null && old != SelfId)
        {
            var reply = await CallAsync(old, "handover", new JsonObject { ["record"] = rec.ToJson() }, ct);
            // No answer: the old home is unreachable. A card-signed move still takes over here; handover is retried later.
            // An answer that refuses keeps the current behavior.
            if (reply is null) deferred = true;
            else
            {
                var err = (string?)reply["error"];
                if (err is not null && err != "not-home") return (409, new { ok = false, error = "friends-home-refused", reason = err });
                if (err is null) merged = MergeList(pilot, reply, old);
            }
        }
        lock (_gate)
        {
            _st.Homes[pilot] = rec;
            _st.Known.Remove(pilot);
            // pairs with this player that were cross-server are now plain local pairs
            foreach (var l in _st.Links.Values.Where(l => l.Remote == pilot && HomedHereLocked(l.Local)).ToList()) _st.Links.Remove(Key(l.Local, l.Remote));
            AdoptLocalLinksLocked(pilot);
            if (!_st.LegacyPending.Contains(pilot)) _st.LegacyPending.Add(pilot);
            if (deferred && old is not null)
            {
                _st.PendingHandover[pilot] = old;
                if (!_st.RemovedWhileAway.ContainsKey(pilot)) _st.RemovedWhileAway[pilot] = new();
            }
            else _st.PendingHandover.Remove(pilot);
            Persist();
        }
        Log?.Invoke(deferred
            ? $"federated friends: pilot {pilot} moved friends home here while {_peers.NameOf(old!)} didn't answer; handover will retry"
            : $"federated friends: pilot {pilot} moved friends home here ({merged} merged)");
        return (200, new { ok = true, home = SelfId, name = _peers.NameOf(SelfId), moved = old is not null && old != SelfId, merged });
    }

    private void NoteRemovedWhileAway(uint pilot, uint other)
    {
        lock (_gate)
        {
            if (!_st.RemovedWhileAway.TryGetValue(pilot, out var set)) return;
            if (set.Add(other)) Persist();
        }
    }

    private void ClearRemovedWhileAway(uint pilot, uint other)
    {
        lock (_gate)
        {
            if (_st.RemovedWhileAway.TryGetValue(pilot, out var set) && set.Remove(other)) Persist();
        }
    }

    private bool DroppedWhileAway(uint pilot, uint other)
    {
        lock (_gate) return _st.RemovedWhileAway.TryGetValue(pilot, out var set) && set.Contains(other);
    }

    /// <summary>Merge accepted friendships and blocks from another server's copy of a player's list.</summary>
    private int MergeList(uint pilot, JsonObject list, string fromServer)
    {
        var n = 0;
        if (list["name"] is JsonNode nm) _store.NoteName(pilot, (string?)nm);
        if (list["blocks"] is JsonArray blocks)
            foreach (var b in blocks.Take(_store.MaxBlocked)) { var t = HomeRecord.U(b); if (t != 0) _store.MergeBlock(pilot, t); }
        if (list["friends"] is JsonArray friends)
            foreach (var f in friends.Take(_store.MaxFriends))
            {
                if (f is not JsonObject fo) continue;
                var other = HomeRecord.U(fo["pilot"]);
                if (other == 0 || other == pilot) continue;
                if (DroppedWhileAway(pilot, other)) continue;
                DateTime? since = null;
                if ((long?)fo["since"] is long s && s > 0) since = DateTimeOffset.FromUnixTimeSeconds(s).UtcDateTime;
                if (!_store.MergeFriendship(pilot, other, (string?)fo["name"], since) && _store.StateOf(pilot, other) != FriendLinkState.Friends) continue;
                n++;
                lock (_gate)
                {
                    if (Eligible(other) && !(_st.Homes.TryGetValue(other, out var oh) && oh.MovedTo is null))
                    {
                        var key = Key(pilot, other);
                        var l = _st.Links.GetValueOrDefault(key) ?? new FedLink { Local = pilot, Remote = other };
                        l.Phase = "friends"; l.Updated = Unix; l.Server ??= _st.Known.GetValueOrDefault(other)?.Server;
                        _st.Links[key] = l;
                    }
                }
            }
        return n;
    }

    private JsonObject ListOf(uint pilot) => new()
    {
        ["name"] = _store.NameOf(pilot),
        ["friends"] = new JsonArray(_store.FriendsOf(pilot).Select(f => (JsonNode)new JsonObject
        {
            ["pilot"] = f.Other, ["name"] = f.Name, ["since"] = new DateTimeOffset(DateTime.SpecifyKind(f.Since, DateTimeKind.Utc)).ToUnixTimeSeconds(),
        }).ToArray()),
        ["blocks"] = new JsonArray(_store.BlocksOf(pilot).Select(b => (JsonNode)b).ToArray()),
    };

    /// <summary>The player's Client is talking to a server that isn't their home: forward the call there.</summary>
    public async Task<(int Status, JsonNode? Body)> ProxyAsync(string home, string kind, uint pilot, JsonObject args, ProofBundle proof, CancellationToken ct = default)
    {
        NoteSeen(pilot);
        var reply = await CallAsync(home, "proxy", new JsonObject { ["pilot"] = pilot, ["kind"] = kind, ["args"] = args.DeepClone(), ["proof"] = proof.ToJson() }, ct);
        if (reply is null) return (503, new JsonObject { ["ok"] = false, ["error"] = "friends-home-unreachable", ["message"] = "Your friends server didn't answer. Try again soon." });
        if (reply["moved"] is JsonNode mv && HomeRecord.From(mv) is { } rec && Acceptable(rec, home))
        {
            Learn(rec);
            if (rec.Server != home && rec.Server != SelfId) return await ProxyAsync(rec.Server, kind, pilot, args, proof, ct);
            if (rec.Server == SelfId) return (409, new JsonObject { ["ok"] = false, ["error"] = "friends-home-moved" });
        }
        if ((string?)reply["error"] is { } err) return (err == "proof" ? 403 : 409, new JsonObject { ["ok"] = false, ["error"] = "friends-" + err });
        return ((int?)reply["status"] ?? 200, reply["body"]?.DeepClone());
    }

    // ------------------------------------------------------------------ presence

    /// <summary>A player's card is in use here (cabinet or Client call). Remote homes hear about it in batches.</summary>
    public void NoteSeen(uint pilot)
    {
        if (!_cfg.Enabled || !Eligible(pilot)) return;
        lock (_gate)
        {
            _lastSeen[pilot] = Unix;
            if (!(_st.Homes.TryGetValue(pilot, out var h) && h.MovedTo is null)) _seenOut.Add(pilot);
        }
    }

    private string LocalPresence(uint pilot)
    {
        if (CardInHere?.Invoke(pilot) == true) return "online";
        lock (_gate) return _lastSeen.TryGetValue(pilot, out var t) && Unix - t <= OnlineSeenSeconds ? "online" : "offline";
    }

    private void Decorate(uint viewer, FriendEntry e)
    {
        if (!_cfg.Enabled) return;
        FedLink? l;
        lock (_gate) l = _st.Links.GetValueOrDefault(Key(viewer, e.PilotId));
        if (l != null)
        {
            if (l.Server is { } s && s != SelfId) e.Home = _peers.NameOf(s);
            e.Delivery = l.Phase switch
            {
                "sent" => Queued(viewer, e.PilotId) ? "queued" : "sent",
                "accepting" or "prepared" => "confirming",
                "failed" => "failed",
                _ => null,
            };
        }
        if (!_cfg.Presence || e.Kind != "friend") return;
        if (l is { Phase: "friends", Server: not null })
        {
            lock (_gate)
            {
                if (_presence.TryGetValue(e.PilotId, out var p) && Unix - p.At <= _cfg.PresenceTtlSeconds) e.Presence = p.State;
                else { e.Presence = _presence.TryGetValue(e.PilotId, out var old) ? old.State : "unknown"; _presenceWanted.Add(e.PilotId); }
            }
        }
        else if (l is null || l.Server is null) e.Presence = LocalPresence(e.PilotId);
    }

    private bool Queued(uint from, uint to)
    {
        lock (_gate) return _st.Outbox.Any(o => o.From == from && o.To == to && o.Attempts > 0 && o.LastError is not null);
    }

    // ------------------------------------------------------------------ peer side (/fed/v1/friends/{op})

    public async Task<JsonObject> HandleAsync(string from, string op, JsonObject body)
    {
        if (!_cfg.Enabled) return Err("off");
        if (from != SelfId && !_peers.IsFriendPeer(from)) return Err("not-a-friends-peer");
        if (_cfg.MutedPeers.Contains(from)) return Err("muted");
        try
        {
            return op switch
            {
                "locate" => Locate(from, body),
                "op" => ApplyOp(from, body),
                "sync" => Sync(from, body),
                "presence" => Presence(from, body),
                "seen" => Seen(body),
                "handover" => Handover(from, body),
                "legacy" => Legacy(from, body),
                "merge" => Merge(from, body),
                "proxy" => await Proxied(from, body),
                _ => Err("unknown op"),
            };
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or JsonException or ArgumentException)
        {
            return Err("bad request");
        }
    }

    private static JsonObject Err(string e) => new() { ["error"] = e };

    private JsonObject Locate(string from, JsonObject body)
    {
        lock (_gate)
            if (!Take(_peerLocates, from, _cfg.MaxLocatesPerPeerPerMinute, 60)) return Err("rate-limited");
        var homes = new JsonArray();
        if (body["pilots"] is JsonArray a)
            foreach (var n in a.Take(100))
            {
                var p = HomeRecord.U(n);
                lock (_gate)
                    if (_st.Homes.TryGetValue(p, out var h)) homes.Add(h.ToJson());
            }
        return new JsonObject { ["homes"] = homes };
    }

    /// <summary>A cross-server operation from the sender's home to the receiver's home.</summary>
    private JsonObject ApplyOp(string sender, JsonObject b)
    {
        var id = (string?)b["id"] ?? "";
        var kind = (string?)b["kind"] ?? "";
        var from = HomeRecord.U(b["from"]);
        var to = HomeRecord.U(b["to"]);
        if (id.Length is 0 or > 64 || from == 0 || to == 0 || from == to) return Err("bad request");
        if (!Eligible(from) || !Eligible(to)) return Err("excluded");
        lock (_gate)
        {
            if (!_st.Homes.TryGetValue(to, out var home)) return Err("not-home");
            if (home.MovedTo is not null) return new JsonObject { ["moved"] = home.ToJson() };
        }
        HomeRecord? rec = null;
        if (sender != SelfId)
        {
            rec = HomeRecord.From(b["record"]);
            if (rec is null || rec.Pilot != from || rec.Server != sender || !Acceptable(rec, sender)) return Err("home-record");
            lock (_gate)
                if (_st.Known.TryGetValue(from, out var k) && k.Server != sender && k.Beats(rec)) return Err("stale-home");
            Learn(rec);
        }
        var card = CardKnown(from);
        var proof = ProofBundle.From(b["proof"]);
        if (kind is "request" or "accept" or "remove")
        {
            if (proof is null || card is null || !Consent(kind, proof, from, to, card, id)) return Err("proof");
        }
        var name = (string?)b["name"];
        switch (kind)
        {
            case "request":
            {
                if (!_cfg.AcceptRemoteRequests) return new JsonObject { ["result"] = "Refused" };
                var info = _store.LinkInfo(from, to);
                if (info is { State: FriendLinkState.Friends })
                {
                    SetLink(to, from, "friends", sender, null);
                    return new JsonObject { ["result"] = "Friends" };
                }
                if (info is { } i && i.RequestedBy == to)
                {
                    // both asked: the receiver's own request is its consent, so this works like their accept
                    if (!_store.FinalizeFriends(to, from)) return new JsonObject { ["result"] = "RefusedLimit" };
                    SetLink(to, from, "prepared", sender, null);
                    return new JsonObject { ["result"] = "Prepared" };
                }
                if (info is not null) return new JsonObject { ["result"] = "Sent" };
                lock (_gate)
                {
                    if (!Take(_peerRequests, sender, _cfg.MaxNewRequestsPerPeerPerHour, 3600, dry: true) ||
                        !Take(_senderRequests, from, _cfg.MaxNewRequestsPerSenderPerHour, 3600, dry: true))
                        return Err("rate-limited");
                    if (_st.Links.Values.Count(l => l.Phase == "incoming" && l.Server == sender) >= _cfg.MaxIncomingPerPeer) return Err("rate-limited");
                }
                var r = _store.ApplyRemoteRequest(from, name, to);
                if (r == FriendResult.Sent && _store.LinkInfo(from, to) is not null)
                {
                    lock (_gate) { Take(_peerRequests, sender, int.MaxValue, 3600); Take(_senderRequests, from, int.MaxValue, 3600); }
                    SetLink(to, from, "incoming", sender, null);
                }
                return new JsonObject { ["result"] = r == FriendResult.RefusedLimit ? "RefusedLimit" : "Sent" };
            }
            case "accept":
            {
                var info = _store.LinkInfo(from, to);
                if (info is null) return new JsonObject { ["result"] = "Withdrawn" };
                if (info.Value.State == FriendLinkState.Friends) { SetLink(to, from, "friends", sender, null); return new JsonObject { ["result"] = "Friends" }; }
                if (info.Value.RequestedBy != to) return new JsonObject { ["result"] = "Withdrawn" };   // our player never asked
                if (!_store.FinalizeFriends(to, from)) return new JsonObject { ["result"] = "RefusedLimit" };
                // prepared: our side shows friends but keeps the link marked until the accepting home confirms
                SetLink(to, from, "prepared", sender, null);
                return new JsonObject { ["result"] = "Prepared" };
            }
            case "confirm":
            {
                var info = _store.LinkInfo(from, to);
                if (info is null) return new JsonObject { ["result"] = "Withdrawn" };
                // only a pair this home already prepared (its own player asked, the other home's accept was checked)
                if (LinkOf(to, from) is not { Phase: "prepared" or "friends" }) return Err("not-prepared");
                _store.FinalizeFriends(to, from);
                SetLink(to, from, "friends", sender, null);
                return new JsonObject { ["result"] = "Friends" };
            }
            case "remove":
            {
                _store.DropLink(from, to);
                lock (_gate) { _st.Links.Remove(Key(to, from)); DropOpsLocked(to, from); Persist(); }
                return new JsonObject { ["result"] = "Removed" };
            }
        }
        return Err("unknown kind");
    }

    /// <summary>The player's card agreed to this kind of operation with this player (and the proof is used once).</summary>
    private bool Consent(string kind, ProofBundle proof, uint from, uint to, string card, string opId)
    {
        if (!proof.Verify(out var p, out var pass, out var unix, out var nonce) || p != from || pass != card) return false;
        if (Unix - unix > (long)(_cfg.OpExpiryDays * 86400) + 3600 || unix - Unix > 600) return false;
        var body = proof.BodyJson();
        if (body is null || proof.Method != "POST") return false;
        var path = proof.Path.ToLowerInvariant();
        bool ok;
        if (path == "/tag/friends/request")
            ok = kind is "request" or "accept" && HomeRecord.U(body["fromPilotId"]) == from && HomeRecord.U(body["toPilotId"]) == to;
        else if (path is "/tag/friends/accept")
            ok = kind == "accept" && HomeRecord.U(body["pilotId"]) == from && Ids(body["others"]).Contains(to);
        else if (path is "/tag/friends/decline" or "/tag/friends/remove" or "/tag/friends/block")
            ok = kind == "remove" && HomeRecord.U(body["pilotId"]) == from && Ids(body["others"]).Contains(to);
        else ok = false;
        if (!ok) return false;
        lock (_gate)
        {
            // one card proof = one operation (retries of the same operation are fine)
            var k = pass + "|" + nonce + "|" + to;
            if (_st.UsedProofs.TryGetValue(k, out var v) && v.Split('|')[0] != opId) return false;
            _st.UsedProofs[k] = opId + "|" + (Unix + (long)(_cfg.OpExpiryDays * 86400) + 7200);
        }
        return true;
    }

    private void SetLink(uint local, uint remote, string phase, string? server, ProofBundle? consent)
    {
        lock (_gate)
        {
            var key = Key(local, remote);
            var l = _st.Links.GetValueOrDefault(key) ?? new FedLink { Local = local, Remote = remote };
            l.Phase = phase; l.Updated = Unix;
            if (server is not null && server != SelfId) l.Server = server;
            if (consent is not null) l.Consent = consent;
            _st.Links[key] = l;
            Persist();
        }
    }

    private JsonObject Sync(string from, JsonObject b)
    {
        var theirs = new Dictionary<string, string>();
        var truncated = false;
        if (b["links"] is JsonArray a)
        {
            if (a.Count > 20000) truncated = true;
            foreach (var n in a.Take(20000))
                if (n is JsonObject o) theirs[Key(HomeRecord.U(o["b"]), HomeRecord.U(o["a"]))] = (string?)o["phase"] ?? "none";
        }
        var mine = SyncList(from);
        // A truncated list is not a full view: missing pairs must not be treated as removals.
        if (!truncated) Reconcile(from, theirs);
        return new JsonObject { ["links"] = mine };
    }

    private JsonArray SyncList(string peer)
    {
        lock (_gate)
            return new JsonArray(_st.Links.Values.Where(l => l.Server == peer && HomedHereLocked(l.Local))
                .Select(l => (JsonNode)new JsonObject { ["a"] = l.Local, ["b"] = l.Remote, ["phase"] = l.Phase }).ToArray());
    }

    private bool HomedHereLocked(uint p) => _st.Homes.TryGetValue(p, out var h) && h.MovedTo is null;

    /// <summary>Compare our pairs with a peer's view (keyed local:remote from our side). Removal wins.</summary>
    private void Reconcile(string peer, Dictionary<string, string> theirs)
    {
        List<FedLink> mine;
        lock (_gate) mine = _st.Links.Values.Where(l => l.Server == peer && HomedHereLocked(l.Local)).ToList();
        foreach (var l in mine)
        {
            var t = theirs.GetValueOrDefault(Key(l.Local, l.Remote), "none");
            switch (l.Phase, t)
            {
                case ("friends" or "prepared" or "accepting" or "incoming", "none"):
                    if (l.Phase == "accepting" && Pending(l.Local, l.Remote, "accept")) break;
                    _store.DropLink(l.Local, l.Remote);
                    lock (_gate) { _st.Links.Remove(Key(l.Local, l.Remote)); Persist(); }
                    break;
                case ("sent", "none"):
                    lock (_gate)
                        if (!_st.Outbox.Any(o => o.From == l.Local && o.To == l.Remote) && l.Consent is not null)
                            Enqueue(new OutOp { Kind = "request", From = l.Local, To = l.Remote, Name = _store.NameOf(l.Local), Proof = l.Consent }, _cfg.RequestExpiryDays);
                    break;
                case ("prepared", "friends"):
                case ("accepting", "friends"):
                    _store.FinalizeFriends(l.Local, l.Remote);
                    SetLink(l.Local, l.Remote, "friends", peer, null);
                    break;
                case ("accepting", "prepared"):
                    _store.FinalizeFriends(l.Local, l.Remote);
                    SetLink(l.Local, l.Remote, "friends", peer, null);
                    lock (_gate) Enqueue(new OutOp { Kind = "confirm", From = l.Local, To = l.Remote }, _cfg.OpExpiryDays);
                    break;
                case ("friends", "prepared"):
                    lock (_gate)
                        if (!Pending(l.Local, l.Remote, "confirm")) Enqueue(new OutOp { Kind = "confirm", From = l.Local, To = l.Remote }, _cfg.OpExpiryDays);
                    break;
            }
        }
        lock (_gate) _st.LastSync[peer] = Unix;
    }

    private bool Pending(uint from, uint to, string kind)
    {
        lock (_gate) return _st.Outbox.Any(o => o.From == from && o.To == to && o.Kind == kind);
    }

    private JsonObject Presence(string from, JsonObject b)
    {
        if (!_cfg.Presence) return Err("off");
        lock (_gate)
        {
            if (_peerPresenceAt.TryGetValue(from, out var t) && Unix - t < _cfg.PresenceMinIntervalSeconds) return Err("rate-limited");
            _peerPresenceAt[from] = Unix;
        }
        var states = new JsonArray();
        var moved = new JsonArray();
        if (b["pairs"] is JsonArray a)
            foreach (var n in a.Take(500))
            {
                if (n is not JsonObject o) continue;
                var asker = HomeRecord.U(o["asker"]);
                var friend = HomeRecord.U(o["friend"]);
                FedLink? l;
                HomeRecord? h;
                lock (_gate) { _st.Homes.TryGetValue(friend, out h); l = _st.Links.GetValueOrDefault(Key(friend, asker)); }
                if (h is null) continue;
                if (h.MovedTo is not null) { moved.Add(h.ToJson()); continue; }
                // mutual friends only, and only when the asker's home is the server asking
                if (l is not { Phase: "friends" } || _store.StateOf(friend, asker) != FriendLinkState.Friends || KnownHome(asker) != from) continue;
                states.Add(new JsonObject { ["friend"] = friend, ["asker"] = asker, ["state"] = LocalPresence(friend) });
            }
        return new JsonObject { ["states"] = states, ["moved"] = moved };
    }

    private JsonObject Seen(JsonObject b)
    {
        if (b["pilots"] is JsonArray a)
            foreach (var n in a.Take(500))
            {
                var p = HomeRecord.U(n);
                lock (_gate) if (HomedHereLocked(p)) _lastSeen[p] = Unix;
            }
        return new JsonObject { ["ok"] = true };
    }

    /// <summary>The player picked another home (signed): give that server the list and step aside.</summary>
    private JsonObject Handover(string from, JsonObject b)
    {
        var rec = HomeRecord.From(b["record"]);
        if (rec is null || !rec.Explicit || rec.Server != from || !rec.Valid()) return Err("home-record");
        lock (_gate)
        {
            if (!_st.Homes.TryGetValue(rec.Pilot, out var cur)) return Err("not-home");
            if (cur.MovedTo is not null) return cur.MovedTo == from ? ListAndMark(rec) : Err("not-home");
            if (cur.Card != rec.Card) return Err("card-mismatch");
            if (!rec.Beats(cur)) return Err("stale-home");
        }
        return ListAndMark(rec);
    }

    private JsonObject ListAndMark(HomeRecord rec)
    {
        var list = ListOf(rec.Pilot);
        lock (_gate)
        {
            rec.LearnedAt = Unix;
            _st.Homes[rec.Pilot] = Moved(rec);
            foreach (var l in _st.Links.Values.Where(l => l.Local == rec.Pilot).ToList()) _st.Links.Remove(Key(l.Local, l.Remote));
            _st.Outbox.RemoveAll(o => o.From == rec.Pilot && o.Kind != "merge");
            // our players who are friends with the mover now have a cross-server friend
            foreach (var f in _store.FriendsOf(rec.Pilot))
                if (HomedHereLocked(f.Other))
                    _st.Links[Key(f.Other, rec.Pilot)] = new FedLink { Local = f.Other, Remote = rec.Pilot, Phase = "friends", Server = rec.Server, Updated = Unix };
            _st.LegacyPending.Remove(rec.Pilot);
            Persist();
        }
        return list;
    }

    /// <summary>A new home asks for what this server still has of a player's older per-server list (accepted friendships).</summary>
    private JsonObject Legacy(string from, JsonObject b)
    {
        var rec = HomeRecord.From(b["record"]);
        if (rec is null || rec.Server != from || !Acceptable(rec, from)) return Err("home-record");
        lock (_gate)
            if (HomedHereLocked(rec.Pilot)) return Err("home-here");
        Learn(rec);
        return ListOf(rec.Pilot);
    }

    /// <summary>A peer gave up its implicit claim on a player homed here: merge its copy.</summary>
    private JsonObject Merge(string from, JsonObject b)
    {
        var pilot = HomeRecord.U(b["pilot"]);
        lock (_gate) if (!HomedHereLocked(pilot)) return Err("not-home");
        if (b["list"] is not JsonObject list) return Err("bad request");
        return new JsonObject { ["merged"] = MergeList(pilot, list, from) };
    }

    /// <summary>The player's Client is on another server, which forwarded the call with the player's card proof.</summary>
    private async Task<JsonObject> Proxied(string from, JsonObject b)
    {
        var pilot = HomeRecord.U(b["pilot"]);
        var kind = (string?)b["kind"] ?? "";
        var proof = ProofBundle.From(b["proof"]);
        if (proof is null || b["args"] is not JsonObject args) return Err("bad request");
        lock (_gate)
        {
            if (!_st.Homes.TryGetValue(pilot, out var h)) return Err("not-home");
            if (h.MovedTo is not null) return new JsonObject { ["moved"] = h.ToJson() };
        }
        if (!proof.Verify(out var p, out var pass, out var unix, out var nonce) || p != pilot || pass != CardKnown(pilot)) return Err("proof");
        if (Math.Abs(Unix - unix) > 300) return Err("proof");
        lock (_gate)
        {
            var k = "proxy|" + pass + "|" + nonce;
            if (_st.UsedProofs.ContainsKey(k)) return Err("proof");
            _st.UsedProofs[k] = "proxy|" + (Unix + 900);
        }
        if (!ProxyKindMatches(kind, proof, pilot, args)) return Err("proof");
        var (status, body) = await ExecuteAsync(kind, pilot, args, proof);
        return new JsonObject { ["status"] = status, ["body"] = JsonSerializer.SerializeToNode(body, body.GetType(), Json) };
    }

    /// <summary>The forwarded call is the one the card signed (same path, same body; reads sign the path with the pilot).</summary>
    private static bool ProxyKindMatches(string kind, ProofBundle proof, uint pilot, JsonObject args)
    {
        var path = proof.Path.ToLowerInvariant();
        var want = kind switch
        {
            "list" => "/tag/friends/" + pilot,
            "blocked" => "/tag/friends/" + pilot + "/blocked",
            _ => "/tag/friends/" + kind,
        };
        if (path != want) return false;
        if (kind is "list" or "blocked") return proof.Method == "GET";
        if (proof.Method != "POST") return false;
        var signed = proof.BodyJson();
        return signed is not null && JsonNode.DeepEquals(Normalize(signed), Normalize(args));
    }

    private static JsonNode Normalize(JsonObject o)
    {
        var n = new JsonObject();
        foreach (var kv in o.OrderBy(k => k.Key.ToLowerInvariant(), StringComparer.Ordinal)) n[kv.Key.ToLowerInvariant()] = kv.Value?.DeepClone();
        return n;
    }

    // ------------------------------------------------------------------ outbox, sync and presence loop

    private void Enqueue(OutOp op, double expiryDays)
    {
        op.Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        op.Next = Unix;
        op.Expires = Unix + (long)(expiryDays * 86400);
        _st.Outbox.RemoveAll(o => o.From == op.From && o.To == op.To && o.Kind == op.Kind && op.Kind != "merge");
        _st.Outbox.Add(op);
        Persist();
    }

    private void DropOpsLocked(uint from, uint to) => _st.Outbox.RemoveAll(o => o.From == from && o.To == to && o.Kind is "request" or "accept" or "confirm");

    public IReadOnlyList<OutOp> Outbox() { lock (_gate) return _st.Outbox.ToList(); }
    public FedLink? LinkOf(uint local, uint remote) { lock (_gate) return _st.Links.GetValueOrDefault(Key(local, remote)); }

    /// <summary>One pass: deliver due operations, sync with peers that came back, refresh presence, merge older lists.</summary>
    public async Task TickAsync(CancellationToken ct = default)
    {
        if (!_cfg.Enabled) return;
        Expire();
        await DeliverAsync(ct);
        await FinishHandoversAsync(ct);
        await SyncPeersAsync(ct);
        await PresenceAsync(ct);
        await SeenAsync(ct);
        await LegacyAsync(ct);
        await RecheckClaimsAsync(ct);
        await ResolveLinksAsync(ct);
    }

    private void Expire()
    {
        lock (_gate)
        {
            var now = Unix;
            foreach (var op in _st.Outbox.Where(o => o.Expires <= now).ToList())
            {
                _st.Outbox.Remove(op);
                if (op.Kind == "request" && _st.Links.TryGetValue(Key(op.From, op.To), out var l) && l.Phase == "sent")
                {
                    _store.DropLink(op.From, op.To);
                    _st.Links.Remove(Key(op.From, op.To));
                }
                else if (op.Kind == "accept" && _st.Links.TryGetValue(Key(op.From, op.To), out var la)) la.Phase = "failed";
            }
            foreach (var k in _st.UsedProofs.Where(kv => long.TryParse(kv.Value.Split('|')[^1], out var e) && e < now).Select(kv => kv.Key).ToList())
                _st.UsedProofs.Remove(k);
            Persist();
        }
    }

    private async Task DeliverAsync(CancellationToken ct)
    {
        List<OutOp> due;
        lock (_gate) due = _st.Outbox.Where(o => o.Next <= Unix).OrderBy(o => o.Next).Take(200).ToList();
        foreach (var op in due)
        {
            if (ct.IsCancellationRequested) return;
            string? server;
            if (op.Kind == "merge") server = op.LastServer;
            else server = await ResolveAsync(op.To, ct);
            if (server is null) { Retry(op, "looking for player"); continue; }
            JsonObject? reply;
            if (op.Kind == "merge")
                reply = server == SelfId ? null : await CallAsync(server, "merge", new JsonObject { ["pilot"] = op.From, ["list"] = ListOf(op.From) }, ct);
            else
            {
                var body = OpBody(op);
                if (body is null) { Done(op); continue; }   // sender no longer homed here
                reply = server == SelfId ? ApplyOp(SelfId, body) : await CallAsync(server, "op", body, ct);
            }
            if (reply is null) { Retry(op, "peer down"); continue; }
            if (reply["moved"] is JsonNode mv && HomeRecord.From(mv) is { } rec && Acceptable(rec, server))
            {
                Learn(rec);
                lock (_gate) { op.Next = Unix; op.LastServer = rec.Server; Persist(); }
                continue;
            }
            var err = (string?)reply["error"];
            if (err is "rate-limited" or "not-home" or "muted" or "off" or "not-a-friends-peer")
            {
                if (err == "not-home") lock (_gate) _st.Known.Remove(op.To);
                Retry(op, err);
                continue;
            }
            if (err is not null)
            {
                Log?.Invoke($"federated friends: {op.Kind} {op.From}->{op.To} refused by {_peers.NameOf(server)}: {err}");
                if (op.Kind is "request" or "accept") Fail(op);
                Done(op);
                continue;
            }
            OnReply(op, (string?)reply["result"] ?? "", server);
            Done(op);
        }
    }

    private JsonObject? OpBody(OutOp op)
    {
        HomeRecord? rec;
        lock (_gate) { if (!HomedHereLocked(op.From)) return null; rec = _st.Homes[op.From]; }
        return new JsonObject
        {
            ["id"] = op.Id, ["kind"] = op.Kind, ["from"] = op.From, ["to"] = op.To, ["name"] = op.Name ?? _store.NameOf(op.From),
            ["proof"] = op.Proof?.ToJson(), ["record"] = rec.ToJson(),
        };
    }

    private void OnReply(OutOp op, string result, string server)
    {
        switch (op.Kind, result)
        {
            case ("request", "Sent"):
                SetLink(op.From, op.To, "sent", server, null);
                break;
            case ("request" or "accept", "Prepared"):
                if (_store.FinalizeFriends(op.From, op.To))
                {
                    SetLink(op.From, op.To, "friends", server, null);
                    lock (_gate) Enqueue(new OutOp { Kind = "confirm", From = op.From, To = op.To }, _cfg.OpExpiryDays);
                }
                break;
            case ("request" or "accept" or "confirm", "Friends"):
                _store.FinalizeFriends(op.From, op.To);
                SetLink(op.From, op.To, "friends", server, null);
                break;
            case ("request", "Refused" or "RefusedLimit"):
            case ("accept", "Withdrawn" or "RefusedLimit"):
            case ("confirm", "Withdrawn"):
                _store.DropLink(op.From, op.To);
                lock (_gate) { _st.Links.Remove(Key(op.From, op.To)); Persist(); }
                break;
        }
    }

    private void Fail(OutOp op)
    {
        lock (_gate)
            if (_st.Links.TryGetValue(Key(op.From, op.To), out var l)) { l.Phase = "failed"; Persist(); }
    }

    private void Retry(OutOp op, string why)
    {
        lock (_gate)
        {
            op.LastError = why;
            op.Next = Unix + Backoff[Math.Min(op.Attempts, Backoff.Length - 1)];
            op.Attempts++;
            Persist();
        }
    }

    private void Done(OutOp op)
    {
        lock (_gate) { _st.Outbox.Remove(op); Persist(); }
    }

    private async Task SyncPeersAsync(CancellationToken ct)
    {
        foreach (var peer in _peers.FriendPeerIds())
        {
            bool due;
            lock (_gate)
            {
                var last = _st.LastSync.GetValueOrDefault(peer);
                var failed = _peerFailedAt.GetValueOrDefault(peer);
                due = Unix - last >= 86400 || failed > last;
            }
            if (!due) continue;
            await SyncWithAsync(peer, ct);
        }
    }

    public async Task<bool> SyncWithAsync(string peer, CancellationToken ct = default)
    {
        var reply = await CallAsync(peer, "sync", new JsonObject { ["links"] = SyncList(peer) }, ct);
        if (reply is null || reply["error"] is not null) return false;
        var theirs = new Dictionary<string, string>();
        if (reply["links"] is JsonArray a)
            foreach (var n in a)
                if (n is JsonObject o) theirs[Key(HomeRecord.U(o["b"]), HomeRecord.U(o["a"]))] = (string?)o["phase"] ?? "none";
        Reconcile(peer, theirs);
        return true;
    }

    private async Task PresenceAsync(CancellationToken ct)
    {
        if (!_cfg.Presence) return;
        List<FedLink> want;
        lock (_gate)
        {
            want = _st.Links.Values.Where(l => l.Phase == "friends" && l.Server is not null && _presenceWanted.Contains(l.Remote)).ToList();
            _presenceWanted.Clear();
        }
        foreach (var g in want.GroupBy(l => l.Server!))
        {
            var pairs = new JsonArray(g.Take(500).Select(l => (JsonNode)new JsonObject { ["asker"] = l.Local, ["friend"] = l.Remote }).ToArray());
            var r = await CallAsync(g.Key, "presence", new JsonObject { ["pairs"] = pairs }, ct);
            if (r is null) continue;
            var got = new HashSet<uint>();
            if (r["states"] is JsonArray s)
                foreach (var n in s)
                    if (n is JsonObject o) { var f = HomeRecord.U(o["friend"]); got.Add(f); lock (_gate) _presence[f] = ((string?)o["state"] == "online" ? "online" : "offline", Unix); }
            if (r["moved"] is JsonArray mv)
                foreach (var n in mv) if (HomeRecord.From(n) is { } rec && Acceptable(rec, g.Key)) Learn(rec);
            foreach (var l in g) if (!got.Contains(l.Remote)) lock (_gate) _presence[l.Remote] = ("unknown", Unix);
        }
    }

    public async Task RefreshPresenceAsync(CancellationToken ct = default) => await PresenceAsync(ct);

    private async Task SeenAsync(CancellationToken ct)
    {
        List<uint> pilots;
        lock (_gate) { pilots = _seenOut.ToList(); _seenOut.Clear(); }
        if (pilots.Count == 0) return;
        foreach (var g in pilots.GroupBy(p => KnownHome(p)).Where(g => g.Key is not null && g.Key != SelfId))
            await CallAsync(g.Key!, "seen", new JsonObject { ["pilots"] = new JsonArray(g.Take(500).Select(p => (JsonNode)p).ToArray()) }, ct);
    }

    /// <summary>Retry handover for players who moved here while the old home didn't answer. When it returns, the newer
    /// card-signed record wins, the old home steps aside, and its list merges in (a friend dropped here stays dropped).</summary>
    private async Task FinishHandoversAsync(CancellationToken ct)
    {
        List<(uint Pilot, string Old)> pending;
        lock (_gate) pending = _st.PendingHandover.Select(kv => (kv.Key, kv.Value)).ToList();
        foreach (var (pilot, old) in pending)
        {
            if (ct.IsCancellationRequested) return;
            HomeRecord? rec;
            lock (_gate) rec = HomedHereLocked(pilot) ? _st.Homes[pilot] : null;
            if (rec is null || !rec.Explicit)
            {
                lock (_gate) { _st.PendingHandover.Remove(pilot); Persist(); }
                continue;
            }
            var reply = await CallAsync(old, "handover", new JsonObject { ["record"] = rec.ToJson() }, ct);
            if (reply is null) continue;
            var err = (string?)reply["error"];
            if (err is not null && err != "not-home")
            {
                Log?.Invoke($"federated friends: handover of pilot {pilot} from {_peers.NameOf(old)} refused: {err}");
                continue;
            }
            var merged = err is null ? MergeList(pilot, reply, old) : 0;
            lock (_gate)
            {
                _st.PendingHandover.Remove(pilot);
                if (!_st.LegacyPending.Contains(pilot)) _st.LegacyPending.Add(pilot);
                Persist();
            }
            Log?.Invoke($"federated friends: pilot {pilot} handover from {_peers.NameOf(old)} finished ({merged} merged)");
        }
    }

    private async Task LegacyAsync(CancellationToken ct)
    {
        List<uint> pilots;
        lock (_gate) pilots = _st.LegacyPending.Take(20).ToList();
        foreach (var pilot in pilots)
        {
            HomeRecord? rec;
            lock (_gate) rec = HomedHereLocked(pilot) ? _st.Homes[pilot] : null;
            if (rec is null) { lock (_gate) _st.LegacyPending.Remove(pilot); continue; }
            var all = true;
            foreach (var peer in _peers.FriendPeerIds())
            {
                var r = await CallAsync(peer, "legacy", new JsonObject { ["record"] = rec.ToJson() }, ct);
                if (r is null) { all = false; continue; }
                if (r["error"] is null) MergeList(pilot, r, peer);
            }
            if (all) lock (_gate) { _st.LegacyPending.Remove(pilot); Persist(); }
        }
    }

    private async Task RecheckClaimsAsync(CancellationToken ct)
    {
        List<uint> pilots;
        lock (_gate) pilots = _st.Homes.Values.Where(h => h.MovedTo is null && !h.Checked).Select(h => h.Pilot).Take(20).ToList();
        foreach (var p in pilots)
        {
            var (best, all) = await LocateAsync(p, ct);
            if (best != null) Learn(best);
            if (all) lock (_gate) if (_st.Homes.TryGetValue(p, out var h) && h.MovedTo is null) { h.Checked = true; Persist(); }
        }
    }

    private async Task ResolveLinksAsync(CancellationToken ct)
    {
        List<FedLink> open;
        lock (_gate) open = _st.Links.Values.Where(l => l.Server is null).Take(20).ToList();
        foreach (var l in open)
        {
            var h = await ResolveAsync(l.Remote, ct);
            if (h is null) continue;
            lock (_gate)
            {
                if (h == SelfId) _st.Links.Remove(Key(l.Local, l.Remote));   // both live here now: a plain local pair
                else l.Server = h;
                Persist();
            }
        }
    }

    private async Task<JsonObject?> CallAsync(string server, string op, JsonObject body, CancellationToken ct)
    {
        JsonObject? r;
        try { r = await _peers.CallAsync(server, op, body, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { r = null; }
        lock (_gate)
        {
            if (r is null) _peerFailedAt[server] = Unix;
        }
        return r;
    }

    // ------------------------------------------------------------------ helpers

    private static string Key(uint local, uint remote) => local.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + remote.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private bool Take<TK>(Dictionary<TK, Queue<long>> map, TK key, int max, int windowSeconds, bool dry = false) where TK : notnull
    {
        if (!map.TryGetValue(key, out var q)) map[key] = q = new Queue<long>();
        while (q.Count > 0 && Unix - q.Peek() >= windowSeconds) q.Dequeue();
        if (q.Count >= max) return false;
        if (!dry) q.Enqueue(Unix);
        return true;
    }

    private void Load()
    {
        if (_path is null || !File.Exists(_path)) return;
        try { _st = JsonSerializer.Deserialize<FederatedFriendsState>(File.ReadAllText(_path), Json) ?? new(); }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            Log?.Invoke("federated friends: state file unreadable, starting empty (" + ex.GetType().Name + ")");
            _st = new();
        }
        _st.PendingHandover ??= new();
        _st.RemovedWhileAway ??= new();
        _st.LegacyPending ??= new();
        _st.Homes ??= new();
        _st.Known ??= new();
        _st.Links ??= new();
        _st.Outbox ??= new();
        _st.UsedProofs ??= new();
        _st.LastSync ??= new();
    }

    private void Persist()
    {
        if (_path is null) return;
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_st, Json));
        File.Move(tmp, _path, overwrite: true);
    }

    public object Capabilities(bool autoCreateTagTeam) => new
    {
        sharedAuthority = false, autoCreateTagTeam, deleteTagTeams = true, cardProofRequired = false,
        crossServer = true, presence = _cfg.Presence, serverId = SelfId, serverName = _peers.NameOf(SelfId),
    };
}
