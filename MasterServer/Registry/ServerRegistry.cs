using Exvs2.Master.Protocol;

namespace Exvs2.Master.Registry;

/// <summary>Filters for the public list (GET /api/v1/servers query string).</summary>
public sealed class ListFilter
{
    public string? Region { get; set; }
    /// <summary>[2026-11-20 region] Exact region code (NA, EU, ...).</summary>
    public string? RegionCode { get; set; }
    public string? GameVersion { get; set; }
    /// <summary>Server version prefix, e.g. "0.7" or "0.7.0+abc1234".</summary>
    public string? Version { get; set; }
    /// <summary>Substring of name, description or region.</summary>
    public string? Q { get; set; }
    public int MinOnline { get; set; }
    public bool HasLms { get; set; }
    /// <summary>[2026-11-20] Only servers that enforce the connection filter.</summary>
    public bool ConnFilterOnly { get; set; }
    public bool VerifiedOnly { get; set; }
    /// <summary>"players" (default), "name", "region", "newest".</summary>
    public string? Sort { get; set; }
    public int Limit { get; set; } = 200;
}

/// <summary>
/// Live registrations, one per server key. In memory only: servers re-register with their next heartbeat after a
/// master restart. Entries go stale (hidden) after StaleAfterSeconds and are forgotten after ForgetAfterSeconds.
/// </summary>
public sealed class ServerRegistry
{
    public const int NameMax = 40, RegionMax = 24, DescriptionMax = 160, VersionMax = 48, MaxLms = 32, LmIdMax = 32, CountMax = 100_000;

    public sealed class Entry
    {
        public string Id = "";
        public HeartbeatRequest Data = new();
        public string Endpoint = "";
        public DateTime FirstSeen, LastSeen;
        public string RemoteAddress = "";
        public long Heartbeats;
        public bool Verified;
        public DateTime? VerifiedAt, VerifyAttemptAt;
        public string? VerifyError;
        /// <summary>[fed-release] Relayed from a peer master's list (its host), null = registered here.</summary>
        public string? RelayedBy;
        /// <summary>[fed-release] Relayed rows: when this master last got it from a peer.</summary>
        public DateTime ReceivedAt;
        /// <summary>[2026-12-08 cross-match links] The federation id from this server's own verified descriptor (null = none) and the
        /// peers it said it can reach (null = it didn't say). See <see cref="CrossMatchLinks"/>.</summary>
        public string? FedId;
        public List<string>? FedLinks;
    }

    public sealed record UpsertResult(bool Ok, string? Error, List<string> Warnings, bool Listed);

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    /// <summary>[fed-release] Rows from peer masters' lists, by the server's federation id (its descriptor).</summary>
    private readonly Dictionary<string, Entry> _relayed = new(StringComparer.Ordinal);
    private readonly Func<MasterOptions> _opt;
    private readonly IClock _clock;

    public ServerRegistry(Func<MasterOptions> options, IClock clock)
    {
        _opt = options;
        _clock = clock;
    }

    public static string Clean(string? s, int max)
    {
        var t = new string((s ?? "").Where(c => !char.IsControl(c) && c != '<' && c != '>').ToArray()).Trim();
        while (t.Contains("  ", StringComparison.Ordinal)) t = t.Replace("  ", " ", StringComparison.Ordinal);
        return t.Length > max ? t[..max].TrimEnd() : t;
    }

    public static string CleanVersion(string? s)
    {
        var t = new string((s ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+' or '_' or '/').ToArray());
        return t.Length > VersionMax ? t[..VersionMax] : t;
    }

    private static int Count(int n) => Math.Clamp(n, 0, CountMax);

    /// <summary>[2026-11-20 card sign-in] Hub address: a usable public host and port (private addresses only with
    /// AllowPrivateEndpoints), else dropped with a warning. Card sign-in is listed only with a valid key fingerprint.</summary>
    public static HubInfo? CleanHub(HubInfo? h, bool allowPrivate, List<string> warnings)
    {
        if (h is null) return null;
        var c = h.Cleaned();
        if (c is null) { warnings.Add("hub address is not a usable host and port; not listed"); return null; }
        if (!allowPrivate && EndpointRules.IsPrivateHost(c.Host)) { warnings.Add("hub address must be a public address; not listed"); return null; }
        if (h.CardSignin && !c.CardSignin) warnings.Add("card sign-in needs the hub's key fingerprint (43 characters); listed without card sign-in");
        return c;
    }

    public UpsertResult Upsert(string serverId, string fallbackName, HeartbeatRequest req, string remoteAddress, Func<string, bool>? keyActive = null)
    {
        var o = _opt();
        var warnings = new List<string>();
        var endpoint = EndpointRules.Normalize(req.Endpoint, o.AllowPrivateEndpoints, out var problem);
        if (endpoint is null) return new(false, problem, warnings, false);
        var name = Clean(req.Name, NameMax);
        if (name.Length == 0) { name = Clean(fallbackName, NameMax); warnings.Add("name was empty; using the key label"); }
        var lms = new List<LmSummary>();
        foreach (var lm in req.Lms ?? new())
        {
            if (lms.Count >= MaxLms) { warnings.Add($"only the first {MaxLms} LMs are listed"); break; }
            var id = Clean(lm.Id, LmIdMax);
            if (id.Length == 0) continue;
            var g = Clean(lm.Group, LmIdMax);
            lms.Add(new LmSummary { Id = id, Name = Clean(lm.Name, NameMax) is { Length: > 0 } n ? n : id, MaxCabs = Math.Clamp(lm.MaxCabs, 1, 16), Group = g.Length > 0 ? g : null });
        }
        var clean = new HeartbeatRequest
        {
            Name = name, Region = Clean(req.Region, RegionMax), Description = Clean(req.Description, DescriptionMax), Endpoint = endpoint,
            Version = CleanVersion(req.Version), GameVersion = CleanVersion(req.GameVersion),
            Online = Count(req.Online), Searching = Count(req.Searching), InMatch = Count(req.InMatch), Matches = Count(req.Matches),
            Lms = lms, Listed = req.Listed, SharedQueues = req.SharedQueues, Boot = CleanVersion(req.Boot) is { Length: > 0 } b ? b : null,
            ConnFilter = req.ConnFilter?.Cleaned(),
            RegionCode = RegionCodes.Clean(req.RegionCode),
            Caps = FedCaps.Clean(req.Caps),
            Hub = CleanHub(req.Hub, o.AllowPrivateEndpoints, warnings),
        };
        var now = _clock.UtcNow;
        lock (_gate)
        {
            // [exvs2-lobbies 2026-11-20] A registration whose key was removed or disabled (e.g. "keys remove" on the CLI, then
            // a new key for the same server) no longer holds its endpoint, so a re-issued key works at once instead of
            // getting 409 until the old row is forgotten.
            var dup = _entries.Values.FirstOrDefault(e => e.Id != serverId && e.Endpoint == endpoint && !IsStale(e, now, o)
                && (keyActive?.Invoke(e.Id) ?? true));
            if (dup is not null) return new(false, "another registered server already uses this endpoint", warnings, false);
            if (!_entries.TryGetValue(serverId, out var entry))
            {
                if (_entries.Count >= Math.Max(1, o.MaxServers)) return new(false, "the master's server list is full", warnings, false);
                _entries[serverId] = entry = new Entry { Id = serverId, FirstSeen = now };
            }
            if (entry.Endpoint != endpoint) { entry.Verified = false; entry.VerifiedAt = null; entry.VerifyAttemptAt = null; entry.VerifyError = null; }
            entry.Data = clean;
            entry.FedId = FedIdOf(req.Descriptor, now);
            entry.FedLinks = req.FedLinks is null ? null : CrossMatchLinks.CleanLinks(req.FedLinks);
            entry.Endpoint = endpoint;
            entry.LastSeen = now;
            entry.RemoteAddress = remoteAddress;
            entry.Heartbeats++;
            if (o.RequireVerified && !entry.Verified) warnings.Add("listed once the master reaches the endpoint's /status");
            return new(true, null, warnings, clean.Listed);
        }
    }

    /// <summary>The federation id of a descriptor that verifies (self-signed, id = hash of its key), else null.</summary>
    private static string? FedIdOf(System.Text.Json.Nodes.JsonObject? descriptor, DateTime now) =>
        descriptor is not null && FedDescriptor.TryVerify(descriptor, new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc)), out var info, out _) ? info!.ServerId : null;

    public bool Remove(string serverId) { lock (_gate) return _entries.Remove(serverId); }

    // ------------------------------------------------------------------ [2026-11-23 fed-release] relayed rows

    /// <summary>
    /// Rows from a peer master's public list. Each is taken only when a valid self-signed descriptor in
    /// <paramref name="descriptors"/> names the same endpoint (so a peer can't list endpoints no server signed); the
    /// name and versions come from that descriptor, the counts from the peer. Keyed by the server's federation id.
    /// </summary>
    public int OfferRelayed(IEnumerable<ServerListEntry> rows, string via, DescriptorStore descriptors)
    {
        var o = _opt();
        var now = _clock.UtcNow;
        var n = 0;
        foreach (var r in rows)
        {
            if (r is null) continue;
            var endpoint = EndpointRules.Normalize(r.Endpoint, o.AllowPrivateEndpoints, out _);
            if (endpoint is null) continue;
            var d = descriptors.FindByEndpoint(endpoint, o.AllowPrivateEndpoints);
            if (d is null) continue;
            var originSeen = r.LastSeen.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(r.LastSeen, DateTimeKind.Utc) : r.LastSeen.ToUniversalTime();
            if (originSeen > now.AddSeconds(Math.Max(0, o.MaxClockSkewSeconds))) originSeen = now;
            var data = new HeartbeatRequest
            {
                Name = Clean(d.Name, NameMax) is { Length: > 0 } dn ? dn : Clean(r.Name, NameMax),
                Region = Clean(r.Region, RegionMax), Description = Clean(r.Description, DescriptionMax), Endpoint = endpoint,
                Version = CleanVersion(d.Version), GameVersion = CleanVersion(d.GameVersion),
                Online = Count(r.Online), Searching = Count(r.Searching), InMatch = Count(r.InMatch), Matches = Count(r.Matches),
                Lms = (r.Lms ?? new()).Take(MaxLms).Select(l => new LmSummary { Id = Clean(l.Id, LmIdMax), Name = Clean(l.Name, NameMax), MaxCabs = Math.Clamp(l.MaxCabs, 1, 16), Group = l.Group is null ? null : Clean(l.Group, LmIdMax) })
                    .Where(l => l.Id.Length > 0).ToList(),
                Listed = true, SharedQueues = d.SharedQueues, ConnFilter = r.ConnFilter?.Cleaned(), RegionCode = RegionCodes.Clean(r.RegionCode),
                Caps = FedCaps.Clean(r.Caps), Hub = r.Hub is null ? null : CleanHub(r.Hub, o.AllowPrivateEndpoints, new List<string>()),
            };
            lock (_gate)
            {
                if (_relayed.TryGetValue(d.ServerId, out var have) && have.LastSeen > originSeen && have.RelayedBy != via) continue;   // a fresher copy via another peer
                if (have is null && _relayed.Count >= Math.Max(1, o.MaxServers)) continue;
                if (have is null) _relayed[d.ServerId] = have = new Entry { Id = d.ServerId, FirstSeen = r.FirstSeen == default ? now : r.FirstSeen };
                if (have.Endpoint != endpoint) { have.Verified = false; have.VerifiedAt = null; have.VerifyAttemptAt = null; }
                have.Data = data;
                have.Endpoint = endpoint;
                have.LastSeen = have.VerifiedAt is { } va && va > originSeen ? va : originSeen;
                have.ReceivedAt = now;
                have.RelayedBy = Clean(via, 80);
                have.FedId = d.ServerId;   // [2026-12-13 master-list peers] the descriptor that vouches for the row
                n++;
            }
        }
        return n;
    }

    /// <summary>A relayed row is alive while the peer saw the server recently, or this master's own check of it succeeded
    /// recently (so it outlives the peer master going down, but not the server itself).</summary>
    private static bool RelayAlive(Entry e, DateTime now, MasterOptions o)
    {
        var stale = Math.Max(5, o.StaleAfterSeconds);
        var viaPeer = (now - e.ReceivedAt).TotalSeconds <= stale && (now - e.LastSeen).TotalSeconds <= stale + Math.Max(0, o.MaxClockSkewSeconds);
        var ownCheck = e.VerifiedAt is { } v && (now - v).TotalSeconds <= stale;
        return viaPeer || ownCheck;
    }

    /// <summary>Relayed rows due for this master's own /status check (MaintenanceService).</summary>
    public List<Entry> RelayedDue(int max = 20)
    {
        var now = _clock.UtcNow;
        lock (_gate)
            return _relayed.Values.Where(e => e.VerifyAttemptAt is null || (now - e.VerifyAttemptAt.Value).TotalSeconds >= 30)
                .OrderBy(e => e.VerifyAttemptAt ?? DateTime.MinValue).Take(max).Select(Clone).ToList();
    }

    public void MarkRelayedVerified(string id, string endpoint, bool ok, string? error)
    {
        var now = _clock.UtcNow;
        lock (_gate)
        {
            if (!_relayed.TryGetValue(id, out var e) || e.Endpoint != endpoint) return;
            e.VerifyAttemptAt = now;
            if (ok) { e.Verified = true; e.VerifiedAt = now; e.VerifyError = null; if (now > e.LastSeen) e.LastSeen = now; }
            else { e.Verified = false; e.VerifyError = error; }
        }
    }

    public int RelayedCount { get { lock (_gate) return _relayed.Count; } }

    private static bool IsStale(Entry e, DateTime now, MasterOptions o) => (now - e.LastSeen).TotalSeconds > Math.Max(5, o.StaleAfterSeconds);


    /// <summary>Forgets entries silent for ForgetAfterSeconds. Returns how many were removed.</summary>
    public int Sweep()
    {
        var o = _opt();
        var now = _clock.UtcNow;
        lock (_gate)
        {
            var forget = Math.Max(o.StaleAfterSeconds, o.ForgetAfterSeconds);
            var old = _entries.Values.Where(e => (now - e.LastSeen).TotalSeconds > forget).Select(e => e.Id).ToList();
            foreach (var id in old) _entries.Remove(id);
            foreach (var id in _relayed.Values.Where(e => (now - e.LastSeen).TotalSeconds > forget && (now - e.ReceivedAt).TotalSeconds > forget).Select(e => e.Id).ToList())
                _relayed.Remove(id);
            return old.Count;
        }
    }

    /// <summary>Snapshot of every entry (operator page / verifier).</summary>
    public List<Entry> All()
    {
        lock (_gate) return _entries.Values.Select(Clone).ToList();
    }

    private static Entry Clone(Entry e) => new()
    {
        Id = e.Id, Data = e.Data, Endpoint = e.Endpoint, FirstSeen = e.FirstSeen, LastSeen = e.LastSeen, RemoteAddress = e.RemoteAddress,
        Heartbeats = e.Heartbeats, Verified = e.Verified, VerifiedAt = e.VerifiedAt, VerifyAttemptAt = e.VerifyAttemptAt, VerifyError = e.VerifyError,
        RelayedBy = e.RelayedBy, ReceivedAt = e.ReceivedAt, FedId = e.FedId, FedLinks = e.FedLinks,
    };

    public bool IsStale(Entry e) => IsStale(e, _clock.UtcNow, _opt());

    public void MarkVerified(string serverId, string endpoint, bool ok, string? error)
    {
        var now = _clock.UtcNow;
        lock (_gate)
        {
            if (!_entries.TryGetValue(serverId, out var e) || e.Endpoint != endpoint) return;
            e.VerifyAttemptAt = now;
            if (ok) { e.Verified = true; e.VerifiedAt = now; e.VerifyError = null; }
            else { e.Verified = false; e.VerifyError = error; }
        }
    }

    /// <summary>The public list: listed, fresh, key enabled, filters applied.</summary>
    public List<ServerListEntry> Query(ListFilter f, Func<string, bool> keyEnabled)
    {
        var o = _opt();
        var now = _clock.UtcNow;
        IEnumerable<Entry> rows;
        Dictionary<string, CrossMatchInfo> links;
        lock (_gate)
        {
            var own = _entries.Values.Where(e => e.Data.Listed && !IsStale(e, now, o) && keyEnabled(e.Id)).Select(Clone).ToList();
            links = CrossMatchLinks.Compute(own.Select(e => new CrossMatchLinks.Node(e.Id, e.FedId, e.FedLinks)));   // before filters: a search never changes the groups
            // [fed-release] peers' servers this master doesn't have itself (own registration wins, by endpoint)
            if (o.RelayPeerLists)
            {
                var have = own.Select(e => e.Endpoint).ToHashSet(StringComparer.Ordinal);
                own.AddRange(_relayed.Values.Where(e => RelayAlive(e, now, o) && have.Add(e.Endpoint)).Select(Clone));
            }
            rows = own;
        }
        if (o.RequireVerified || f.VerifiedOnly) rows = rows.Where(e => e.Verified);
        if (!string.IsNullOrWhiteSpace(f.Region)) rows = rows.Where(e => e.Data.Region.Equals(f.Region.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(f.RegionCode)) { var rc = RegionCodes.Clean(f.RegionCode); rows = rows.Where(e => rc.Length > 0 && e.Data.RegionCode == rc); }
        if (!string.IsNullOrWhiteSpace(f.GameVersion)) rows = rows.Where(e => e.Data.GameVersion.Equals(f.GameVersion.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(f.Version)) rows = rows.Where(e => e.Data.Version.StartsWith(f.Version.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(f.Q))
        {
            var q = f.Q.Trim();
            rows = rows.Where(e => e.Data.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || e.Data.Description.Contains(q, StringComparison.OrdinalIgnoreCase)
                || e.Data.Region.Contains(q, StringComparison.OrdinalIgnoreCase));
        }
        if (f.MinOnline > 0) rows = rows.Where(e => e.Data.Online >= f.MinOnline);
        if (f.HasLms) rows = rows.Where(e => e.Data.Lms.Count > 0);
        if (f.ConnFilterOnly) rows = rows.Where(e => e.Data.ConnFilter?.Enabled == true);
        rows = (f.Sort ?? "").Trim().ToLowerInvariant() switch
        {
            "name" => rows.OrderBy(e => e.Data.Name, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Id),
            "region" => rows.OrderBy(e => e.Data.Region, StringComparer.OrdinalIgnoreCase).ThenByDescending(e => e.Data.Online).ThenBy(e => e.Id),
            "newest" => rows.OrderByDescending(e => e.FirstSeen).ThenBy(e => e.Id),
            _ => rows.OrderByDescending(e => e.Data.Online).ThenByDescending(e => e.Data.Searching).ThenBy(e => e.Data.Name, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Id),
        };
        return rows.Take(Math.Clamp(f.Limit <= 0 ? 200 : f.Limit, 1, 500)).Select(e => WithLinks(ToPublic(e), e, links)).ToList();
    }

    private static ServerListEntry WithLinks(ServerListEntry row, Entry e, Dictionary<string, CrossMatchInfo> links)
    {
        if (e.RelayedBy is null && links.TryGetValue(e.Id, out var info)) row.CrossMatch = info;
        return row;
    }

    /// <summary>One registered server's public row with its cross-match info (GET /api/v1/servers/{id}).</summary>
    public ServerListEntry ToPublicWithLinks(Entry e, Func<string, bool> keyEnabled)
    {
        var o = _opt();
        var now = _clock.UtcNow;
        Dictionary<string, CrossMatchInfo> links;
        lock (_gate)
            links = CrossMatchLinks.Compute(_entries.Values.Where(x => x.Data.Listed && !IsStale(x, now, o) && keyEnabled(x.Id)).Select(x => new CrossMatchLinks.Node(x.Id, x.FedId, x.FedLinks)));
        return WithLinks(ToPublic(e), e, links);
    }

    public static ServerListEntry ToPublic(Entry e) => new()
    {
        Id = e.Id, Name = e.Data.Name, Region = e.Data.Region, Description = e.Data.Description, Endpoint = e.Endpoint, MatchUrl = e.Endpoint + "/match",
        Version = e.Data.Version, GameVersion = e.Data.GameVersion, Online = e.Data.Online, Searching = e.Data.Searching, InMatch = e.Data.InMatch,
        Matches = e.Data.Matches, Lms = e.Data.Lms.Select(l => new LmSummary { Id = l.Id, Name = l.Name, MaxCabs = l.MaxCabs, Group = l.Group }).ToList(),
        FirstSeen = e.FirstSeen, LastSeen = e.LastSeen, Verified = e.Verified,
        ConnFilter = e.Data.ConnFilter?.Cleaned(),
        RegionCode = RegionCodes.Clean(e.Data.RegionCode),
        Caps = FedCaps.Clean(e.Data.Caps),
        Hub = e.Data.Hub?.Cleaned(),
        RelayedBy = e.RelayedBy,
        FedId = e.FedId,
    };

    /// <summary>[fed-release] A relayed row by id (for GET /api/v1/servers/{id}), when alive.</summary>
    public Entry? FindRelayed(string id)
    {
        var o = _opt();
        lock (_gate) return o.RelayPeerLists && _relayed.TryGetValue(id, out var e) && RelayAlive(e, _clock.UtcNow, o) ? Clone(e) : null;
    }
}
