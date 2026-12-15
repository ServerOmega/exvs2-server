using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ServerInfinite.Matchmaking;

/// <summary>State of a friend link between two wire pilot ids.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FriendLinkState { Pending, Friends }

/// <summary>Outcome of one friend / block action (sent to card servers as a string).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FriendResult
{
    Sent, AlreadyPending, BecameFriends, AlreadyFriends, Accepted, Removed, NotFound,
    Blocked, AlreadyBlocked, Unblocked,
    RefusedBlocked, RefusedYouBlocked, RefusedSelf, RefusedInvalid, RefusedLimit, Disabled,
}

/// <summary>One friendship or pending request. <see cref="A"/> &lt; <see cref="B"/> (one link per pair).</summary>
public sealed class FriendLink
{
    public uint A { get; set; }
    public uint B { get; set; }
    public FriendLinkState State { get; set; }
    /// <summary>Who asked first (the pending request goes from this pilot to the other one).</summary>
    public uint RequestedBy { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? AcceptedUtc { get; set; }
    /// <summary>Last time the game reported the two together (a results-screen friend request comes right after a match).</summary>
    public DateTime? LastPlayedUtc { get; set; }
    /// <summary>"game" (results screen) or "web" (Friends page).</summary>
    public string Source { get; set; } = "game";
    /// <summary>Online tag code created for this friendship (auto team). Never logged unmasked.</summary>
    public string? TagCode { get; set; }

    public uint Other(uint self) => A == self ? B : A;
}

/// <summary>A block (NG) entry: <see cref="By"/> does not want <see cref="Target"/>.</summary>
public sealed class FriendBlock
{
    public uint By { get; set; }
    public uint Target { get; set; }
    public DateTime CreatedUtc { get; set; }
    public string Source { get; set; } = "game";
}

/// <summary>Friends page tabs.</summary>
public static class FriendTabs
{
    public const string Friends = "friends";
    public const string Incoming = "incoming";
    public const string Outgoing = "outgoing";
    public const string Requests = "requests";   // incoming + outgoing
    public const string Blocked = "blocked";

    public static string Normalize(string? tab) => (tab ?? "").Trim().ToLowerInvariant() switch
    {
        Incoming => Incoming,
        Outgoing => Outgoing,
        Requests => Requests,
        Blocked => Blocked,
        _ => Friends,
    };
}

/// <summary>List query: search (name or pilot id), sort, page. Clamped by <see cref="Clamp"/>.</summary>
public sealed class FriendQuery
{
    public string Tab { get; set; } = FriendTabs.Friends;
    public string? Q { get; set; }
    /// <summary>name | added | lastPlayed</summary>
    public string Sort { get; set; } = "added";
    /// <summary>asc | desc (empty = the sort's natural order: name asc, dates desc)</summary>
    public string? Dir { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;

    public const int MaxPageSize = 100;

    public FriendQuery Clamp()
    {
        Tab = FriendTabs.Normalize(Tab);
        Sort = (Sort ?? "").Trim().ToLowerInvariant() switch
        {
            "name" => "name",
            "lastplayed" or "last_played" or "played" => "lastPlayed",
            _ => "added",
        };
        var d = (Dir ?? "").Trim().ToLowerInvariant();
        Dir = d is "asc" or "desc" ? d : (Sort == "name" ? "asc" : "desc");
        PageSize = PageSize <= 0 ? 25 : Math.Min(PageSize, MaxPageSize);
        Page = Math.Max(1, Page);
        Q = string.IsNullOrWhiteSpace(Q) ? null : Q.Trim();
        if (Q is { Length: > 64 }) Q = Q[..64];
        return this;
    }
}

public sealed class FriendEntry
{
    public uint PilotId { get; set; }
    public string Name { get; set; } = "";
    /// <summary>friend | incoming | outgoing | blocked</summary>
    public string Kind { get; set; } = "friend";
    /// <summary>Friends: when it became mutual. Requests / blocks: when it was made.</summary>
    public DateTime AddedUtc { get; set; }
    public DateTime? LastPlayedUtc { get; set; }
    public string Source { get; set; } = "";
    /// <summary>The two share at least one online tag team on the matchmaker.</summary>
    public bool HasTagTeam { get; set; }
    /// <summary>
    /// [2026-11-23] Opaque profile key when this player is currently sharing a profile (the same rule as
    /// GET /tag/profile/{key}: present while the profile is stored, dropped on opt-out / hide / expiry). Null or
    /// omitted otherwise. Never a card, chip or pilot id. Older Clients ignore the field.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileKey { get; set; }
    /// <summary>[2026-12-14 federated friends] Name of the other player's friends home when it's another server. Optional.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Home { get; set; }
    /// <summary>[2026-12-14] Mutual friends only: online | offline | unknown. Optional.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Presence { get; set; }
    /// <summary>[2026-12-14] Cross-server progress: queued | sent | confirming | failed. Optional.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Delivery { get; set; }
}

public sealed class FriendCounts
{
    public int Friends { get; set; }
    public int Incoming { get; set; }
    public int Outgoing { get; set; }
    public int Blocked { get; set; }
}

public sealed class FriendPage
{
    public string Tab { get; set; } = FriendTabs.Friends;
    public string? Q { get; set; }
    public string Sort { get; set; } = "added";
    public string Dir { get; set; } = "desc";
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;
    public int Total { get; set; }
    public int TotalPages { get; set; }
    public List<FriendEntry> Items { get; set; } = new();
    public FriendCounts Counts { get; set; } = new();
}

/// <summary>Result of one action plus any online tag codes it deleted (card servers drop their local rows).</summary>
public sealed class FriendOutcome
{
    public uint PilotId { get; set; }
    public FriendResult Result { get; set; }
    /// <summary>Set when a request became mutual and an online tag team exists for the pair.</summary>
    public string? TagCode { get; set; }
    public bool TagTeamCreated { get; set; }
    public List<string> DeletedTagCodes { get; set; } = new();

    public bool Ok => Result is FriendResult.Sent or FriendResult.AlreadyPending or FriendResult.BecameFriends
        or FriendResult.AlreadyFriends or FriendResult.Accepted or FriendResult.Removed or FriendResult.Blocked
        or FriendResult.AlreadyBlocked or FriendResult.Unblocked;
}

/// <summary>
/// Friend requests, friendships and block lists shared by every card server (lives with /tag on the matchmaker).
/// Keys are wire pilot ids (ServerId * 1_000_000 + local card id). JSON-backed with atomic writes, thread-safe.
///
/// Policy (2026-11-15):
///  * A → B is a pending request. It becomes a friendship when B also requests A (in game or on the Friends page) or
///    B accepts it. With <see cref="AutoTagTeam"/> the matchmaker then makes sure the two share a joined online tag
///    team (the official service turned a friend request into an online tag team).
///  * A block (NG) removes any friendship or request between the two, and the blocked player cannot send the
///    blocker a request (RefusedBlocked); the blocker must unblock before requesting (RefusedYouBlocked).
///  * Removing a friend or blocking never deletes online tag teams unless the caller asks (deleteTagTeams).
/// Never stores card access codes / chip ids.
/// </summary>
public sealed class FriendStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _gate = new();
    private readonly string? _path;
    // adjacency: pilot -> other -> link (each link is in both pilots' maps)
    private readonly Dictionary<uint, Dictionary<uint, FriendLink>> _links = new();
    // blocker -> target -> block
    private readonly Dictionary<uint, Dictionary<uint, FriendBlock>> _blocks = new();
    // target -> blockers (reverse index for "is this sender blocked by the target")
    private readonly Dictionary<uint, HashSet<uint>> _blockedBy = new();
    private readonly Dictionary<uint, string> _names = new();

    public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>Online tag store used to create / find / delete the pair's team. Null = no tag integration.</summary>
    public TagInviteStore? Tags { get; set; }
    public bool AutoTagTeam { get; set; } = true;

    /// <summary>
    /// [2026-11-23] Profile key of a pilot who is sharing a profile (null = not sharing). Set by Program to
    /// <see cref="PlayerProfileStore.KeyOf"/>. Null (default) leaves <see cref="FriendEntry.ProfileKey"/> unset, so
    /// existing tests and older deployments stay unchanged.
    /// </summary>
    public Func<uint, double, string?>? ProfileKeyOf { get; set; }

    public int MaxFriends { get; set; } = 500;
    public int MaxBlocked { get; set; } = 500;
    public int MaxOutgoing { get; set; } = 100;
    public int MaxIncoming { get; set; } = 200;
    /// <summary>Unanswered requests expire after this long. Null / zero = never.</summary>
    public TimeSpan? PendingTtl { get; set; } = TimeSpan.FromDays(30);

    /// <summary>[2026-12-14 federated friends] Adds home / presence / delivery to each listed row (null = off).</summary>
    public Action<uint, FriendEntry>? Decorate { get; set; }

    /// <summary>Optional log sink (no names, no codes: ids and results only).</summary>
    public Action<string>? Log { get; set; }

    public FriendStore(string? statePath = null)
    {
        _path = string.IsNullOrWhiteSpace(statePath) ? null : statePath;
        if (_path == null || !File.Exists(_path)) return;
        try
        {
            var snap = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(_path), JsonOpts);
            foreach (var l in snap?.Links ?? new())
            {
                if (l.A == 0 || l.B == 0 || l.A == l.B) continue;
                if (l.A > l.B) (l.A, l.B) = (l.B, l.A);
                AddLink(l);
            }
            foreach (var b in snap?.Blocks ?? new())
                if (b.By != 0 && b.Target != 0 && b.By != b.Target) AddBlock(b);
            foreach (var kv in snap?.Names ?? new())
                if (kv.Key != 0 && !string.IsNullOrEmpty(kv.Value)) _names[kv.Key] = TagInviteStore.CleanName(kv.Value);
        }
        catch (Exception)
        {
            // corrupt state: keep the bad file aside and start empty
            try { File.Copy(_path, _path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"), true); } catch { }
            _links.Clear(); _blocks.Clear(); _blockedBy.Clear(); _names.Clear();
        }
    }

    // ---------------------------------------------------------------- actions

    /// <summary>
    /// <paramref name="from"/> asks <paramref name="to"/> to be friends. <paramref name="source"/> "game" (results
    /// screen: also stamps last played) or "web".
    /// </summary>
    public FriendOutcome Request(uint from, string? fromName, uint to, string source = "game")
    {
        var o = new FriendOutcome { PilotId = to };
        if (from == 0 || to == 0) { o.Result = FriendResult.RefusedInvalid; return o; }
        if (from == to) { o.Result = FriendResult.RefusedSelf; return o; }
        var game = source == "game";
        lock (_gate)
        {
            PruneExpired();
            SetName(from, fromName);
            if (IsBlockedLocked(from, to)) { o.Result = FriendResult.RefusedYouBlocked; return Done(o, from); }
            if (IsBlockedLocked(to, from)) { o.Result = FriendResult.RefusedBlocked; return Done(o, from); }
            var now = UtcNow();
            var link = GetLink(from, to);
            if (link != null)
            {
                if (game) link.LastPlayedUtc = now;
                if (link.State == FriendLinkState.Friends)
                {
                    o.Result = FriendResult.AlreadyFriends;
                    EnsureTeam(link, o);
                }
                else if (link.RequestedBy == from)
                {
                    o.Result = FriendResult.AlreadyPending;
                }
                else
                {
                    if (CountFriends(from) >= MaxFriends || CountFriends(to) >= MaxFriends) { o.Result = FriendResult.RefusedLimit; return Done(o, from); }
                    link.State = FriendLinkState.Friends;
                    link.AcceptedUtc = now;
                    o.Result = FriendResult.BecameFriends;
                    EnsureTeam(link, o);
                }
                Persist();
                return Done(o, from);
            }
            if (CountOutgoing(from) >= MaxOutgoing || CountIncoming(to) >= MaxIncoming || CountFriends(from) >= MaxFriends)
            {
                o.Result = FriendResult.RefusedLimit;
                return Done(o, from);
            }
            AddLink(new FriendLink
            {
                A = Math.Min(from, to), B = Math.Max(from, to), State = FriendLinkState.Pending, RequestedBy = from,
                CreatedUtc = now, LastPlayedUtc = game ? now : null, Source = game ? "game" : "web",
            });
            o.Result = FriendResult.Sent;
            Persist();
            return Done(o, from);
        }
    }

    /// <summary><paramref name="by"/> accepts <paramref name="other"/>'s pending request.</summary>
    public FriendOutcome Accept(uint by, string? byName, uint other)
    {
        var o = new FriendOutcome { PilotId = other };
        if (by == 0 || other == 0 || by == other) { o.Result = FriendResult.RefusedInvalid; return o; }
        lock (_gate)
        {
            PruneExpired();
            SetName(by, byName);
            var link = GetLink(by, other);
            if (link == null) { o.Result = FriendResult.NotFound; return Done(o, by); }
            if (link.State == FriendLinkState.Friends) { o.Result = FriendResult.AlreadyFriends; EnsureTeam(link, o); Persist(); return Done(o, by); }
            if (link.RequestedBy != other) { o.Result = FriendResult.NotFound; return Done(o, by); }   // can't accept your own request
            if (CountFriends(by) >= MaxFriends || CountFriends(other) >= MaxFriends) { o.Result = FriendResult.RefusedLimit; return Done(o, by); }
            link.State = FriendLinkState.Friends;
            link.AcceptedUtc = UtcNow();
            o.Result = FriendResult.Accepted;
            EnsureTeam(link, o);
            Persist();
            return Done(o, by);
        }
    }

    /// <summary>Decline an incoming request or cancel an outgoing one.</summary>
    public FriendOutcome Decline(uint by, uint other)
    {
        var o = new FriendOutcome { PilotId = other };
        if (by == 0 || other == 0 || by == other) { o.Result = FriendResult.RefusedInvalid; return o; }
        lock (_gate)
        {
            PruneExpired();
            var link = GetLink(by, other);
            if (link == null || link.State != FriendLinkState.Pending) { o.Result = FriendResult.NotFound; return Done(o, by); }
            RemoveLink(link);
            o.Result = FriendResult.Removed;
            Persist();
            return Done(o, by);
        }
    }

    /// <summary>End a friendship. Online tag teams of the pair are deleted only with <paramref name="deleteTagTeams"/>.</summary>
    public FriendOutcome Remove(uint by, uint other, bool deleteTagTeams = false)
    {
        var o = new FriendOutcome { PilotId = other };
        if (by == 0 || other == 0 || by == other) { o.Result = FriendResult.RefusedInvalid; return o; }
        lock (_gate)
        {
            PruneExpired();
            var link = GetLink(by, other);
            if (link == null || link.State != FriendLinkState.Friends) o.Result = FriendResult.NotFound;
            else { RemoveLink(link); o.Result = FriendResult.Removed; Persist(); }
        }
        if (deleteTagTeams && Tags != null && o.Result is FriendResult.Removed or FriendResult.NotFound)
            o.DeletedTagCodes.AddRange(Tags.DeletePair(by, other));
        return Done(o, by);
    }

    /// <summary>
    /// Block (NG) <paramref name="target"/>: drops any friendship / request between the two. Online tag teams are
    /// deleted only with <paramref name="deleteTagTeams"/> (explicit choice).
    /// </summary>
    public FriendOutcome Block(uint by, uint target, string source = "game", bool deleteTagTeams = false)
    {
        var o = new FriendOutcome { PilotId = target };
        if (by == 0 || target == 0) { o.Result = FriendResult.RefusedInvalid; return o; }
        if (by == target) { o.Result = FriendResult.RefusedSelf; return o; }
        lock (_gate)
        {
            PruneExpired();
            if (IsBlockedLocked(by, target)) o.Result = FriendResult.AlreadyBlocked;
            else if (_blocks.TryGetValue(by, out var mine) && mine.Count >= MaxBlocked) { o.Result = FriendResult.RefusedLimit; return Done(o, by); }
            else
            {
                AddBlock(new FriendBlock { By = by, Target = target, CreatedUtc = UtcNow(), Source = source == "game" ? "game" : "web" });
                o.Result = FriendResult.Blocked;
            }
            var link = GetLink(by, target);
            if (link != null) RemoveLink(link);
            Persist();
        }
        if (deleteTagTeams && Tags != null)
            o.DeletedTagCodes.AddRange(Tags.DeletePair(by, target));
        return Done(o, by);
    }

    public FriendOutcome Unblock(uint by, uint target)
    {
        var o = new FriendOutcome { PilotId = target };
        if (by == 0 || target == 0 || by == target) { o.Result = FriendResult.RefusedInvalid; return o; }
        lock (_gate)
        {
            if (!IsBlockedLocked(by, target)) { o.Result = FriendResult.NotFound; return Done(o, by); }
            RemoveBlock(by, target);
            o.Result = FriendResult.Unblocked;
            Persist();
            return Done(o, by);
        }
    }

    /// <summary>Store a pilot's current name (card servers report it on every tag sync). Returns true when it changed.</summary>
    public bool UpdateName(uint pilot, string? name)
    {
        lock (_gate)
        {
            if (!SetName(pilot, name)) return false;
            Persist();
            return true;
        }
    }

    /// <summary>Most other players one battle result may name (2v2: 1 partner + 2 foes; slack for odd modes).</summary>
    public const int MaxPlayedOthers = 8;

    /// <summary>
    /// A finished battle: <paramref name="self"/>'s card server saved a versus result whose partner / foes were
    /// <paramref name="others"/> (humans only). Stamps last played on every friendship (or pending request) between
    /// <paramref name="self"/> and those players. Each player's own card server reports its own result, so a pair is
    /// stamped when either side's server is updated. Never moves the time backwards. Returns the pilots updated.
    /// </summary>
    public IReadOnlyList<uint> RecordPlayed(uint self, IEnumerable<uint>? others)
    {
        if (self == 0 || others is null) return Array.Empty<uint>();
        var ids = others.Where(o => o != 0 && o != self).Distinct().Take(MaxPlayedOthers).ToList();
        if (ids.Count == 0) return Array.Empty<uint>();
        lock (_gate)
        {
            var now = UtcNow();
            var updated = new List<uint>();
            foreach (var other in ids)
            {
                var link = GetLink(self, other);
                if (link == null) continue;
                if (link.LastPlayedUtc is { } prev && prev >= now) continue;
                link.LastPlayedUtc = now;
                updated.Add(other);
            }
            if (updated.Count > 0) Persist();
            return updated;
        }
    }

    // ---------------------------------------------------------------- queries

    /// <summary>Who <paramref name="by"/> has blocked, newest first (LoadCard NG list, field 25).</summary>
    public IReadOnlyList<uint> BlockedIds(uint by, int max = 100)
    {
        lock (_gate)
        {
            if (!_blocks.TryGetValue(by, out var mine)) return Array.Empty<uint>();
            return mine.Values.OrderByDescending(b => b.CreatedUtc).ThenBy(b => b.Target)
                .Take(Math.Max(0, max)).Select(b => b.Target).ToList();
        }
    }

    /// <summary>True when either pilot has blocked the other.</summary>
    public bool EitherBlocked(uint a, uint b)
    {
        lock (_gate) return IsBlockedLocked(a, b) || IsBlockedLocked(b, a);
    }

    public FriendLinkState? StateOf(uint a, uint b)
    {
        lock (_gate) return GetLink(a, b)?.State;
    }

    public FriendCounts Counts(uint pilot)
    {
        lock (_gate)
        {
            PruneExpired();
            return CountsLocked(pilot);
        }
    }

    /// <summary>One page of a tab (search, sort, paging done here so huge lists never leave the matchmaker).</summary>
    public FriendPage List(uint pilot, FriendQuery? query)
    {
        var q = (query ?? new FriendQuery()).Clamp();
        List<FriendEntry> all;
        FriendCounts counts;
        lock (_gate)
        {
            PruneExpired();
            counts = CountsLocked(pilot);
            all = new List<FriendEntry>();
            if (q.Tab == FriendTabs.Blocked)
            {
                if (_blocks.TryGetValue(pilot, out var mine))
                    foreach (var b in mine.Values)
                        all.Add(new FriendEntry { PilotId = b.Target, Name = NameOf(b.Target), Kind = "blocked", AddedUtc = b.CreatedUtc, Source = b.Source });
            }
            else if (_links.TryGetValue(pilot, out var map))
            {
                foreach (var l in map.Values)
                {
                    var other = l.Other(pilot);
                    string kind = l.State == FriendLinkState.Friends ? "friend" : l.RequestedBy == pilot ? "outgoing" : "incoming";
                    var wanted = q.Tab switch
                    {
                        FriendTabs.Friends => kind == "friend",
                        FriendTabs.Incoming => kind == "incoming",
                        FriendTabs.Outgoing => kind == "outgoing",
                        FriendTabs.Requests => kind != "friend",
                        _ => false,
                    };
                    if (!wanted) continue;
                    all.Add(new FriendEntry
                    {
                        PilotId = other, Name = NameOf(other), Kind = kind,
                        AddedUtc = l.State == FriendLinkState.Friends ? (l.AcceptedUtc ?? l.CreatedUtc) : l.CreatedUtc,
                        LastPlayedUtc = l.LastPlayedUtc, Source = l.Source,
                    });
                }
            }
        }

        IEnumerable<FriendEntry> rows = all;
        if (q.Q != null) rows = rows.Where(e => Matches(e, q.Q));
        var desc = q.Dir == "desc";
        rows = q.Sort switch
        {
            "name" => desc
                ? rows.OrderByDescending(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.PilotId)
                : rows.OrderBy(e => string.IsNullOrEmpty(e.Name) ? 1 : 0).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.PilotId),
            "lastPlayed" => desc
                ? rows.OrderBy(e => e.LastPlayedUtc.HasValue ? 0 : 1).ThenByDescending(e => e.LastPlayedUtc).ThenBy(e => e.PilotId)
                : rows.OrderBy(e => e.LastPlayedUtc.HasValue ? 0 : 1).ThenBy(e => e.LastPlayedUtc).ThenBy(e => e.PilotId),
            _ => desc
                ? rows.OrderByDescending(e => e.AddedUtc).ThenBy(e => e.PilotId)
                : rows.OrderBy(e => e.AddedUtc).ThenBy(e => e.PilotId),
        };
        var filtered = rows.ToList();
        var totalPages = Math.Max(1, (filtered.Count + q.PageSize - 1) / q.PageSize);
        var page = Math.Min(q.Page, totalPages);
        var items = filtered.Skip((page - 1) * q.PageSize).Take(q.PageSize).ToList();
        if (Tags != null)
            foreach (var e in items.Where(e => e.Kind == "friend"))
                e.HasTagTeam = Tags.PairCodes(pilot, e.PilotId).Count > 0;
        // [2026-11-23] Attach a profile key only when that player is sharing (KeyOf is null otherwise). Applied to
        // every tab (friends, incoming, outgoing, blocked): the key is already public on /players and seats when
        // they share, and GET /tag/profile/{key} uses the same rule. Never stored in friends.json.
        if (ProfileKeyOf != null)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
            foreach (var e in items)
                e.ProfileKey = LookupProfileKey(e.PilotId, now);
        }
        if (Decorate != null)
            foreach (var e in items)
                try { Decorate(pilot, e); } catch (Exception) { }
        return new FriendPage
        {
            Tab = q.Tab, Q = q.Q, Sort = q.Sort, Dir = q.Dir!, Page = page, PageSize = q.PageSize,
            Total = filtered.Count, TotalPages = totalPages, Items = items, Counts = counts,
        };
    }

    /// <summary>Case-, width- and kana-insensitive name match, or a pilot id match when the query is all digits.</summary>
    public static bool Matches(FriendEntry e, string q)
    {
        if (q.All(char.IsAsciiDigit) && e.PilotId.ToString(CultureInfo.InvariantCulture).Contains(q, StringComparison.Ordinal))
            return true;
        return CultureInfo.InvariantCulture.CompareInfo.IndexOf(e.Name ?? "", q,
            CompareOptions.IgnoreCase | CompareOptions.IgnoreWidth | CompareOptions.IgnoreKanaType) >= 0;
    }

    public string NameOf(uint pilot)
    {
        lock (_gate) return _names.TryGetValue(pilot, out var n) ? n : "";
    }

    /// <summary>[2026-12-14 unhide] Every pilot name this list knows (a copy).</summary>
    public Dictionary<uint, string> AllNames()
    {
        lock (_gate) return new Dictionary<uint, string>(_names);
    }

    /// <summary>A sharing pilot's profile key, cleaned; null if not sharing, unknown, or the hook throws.</summary>
    private string? LookupProfileKey(uint pilot, double now)
    {
        if (ProfileKeyOf is null || pilot == 0) return null;
        try { return PlayerProfileStore.CleanKey(ProfileKeyOf(pilot, now)); }
        catch (Exception) { return null; }
    }

    // ---------------------------------------------------------------- [2026-12-14] federated friends (Common/Friends/Federated)

    /// <summary>A remote player's request arrives at <paramref name="to"/>'s home: an incoming pending row, never an instant
    /// friendship (a cross-server friendship needs both homes to confirm). Blocked senders are dropped silently.</summary>
    internal FriendResult ApplyRemoteRequest(uint from, string? fromName, uint to)
    {
        if (from == 0 || to == 0 || from == to) return FriendResult.RefusedInvalid;
        lock (_gate)
        {
            PruneExpired();
            SetName(from, fromName);
            if (IsBlockedLocked(to, from) || IsBlockedLocked(from, to)) return FriendResult.Sent;   // no block leak across servers
            var link = GetLink(from, to);
            if (link != null) return link.State == FriendLinkState.Friends ? FriendResult.AlreadyFriends
                : link.RequestedBy == from ? FriendResult.AlreadyPending : FriendResult.AlreadyPending;
            if (CountIncoming(to) >= MaxIncoming || CountFriends(to) >= MaxFriends) return FriendResult.RefusedLimit;
            AddLink(new FriendLink
            {
                A = Math.Min(from, to), B = Math.Max(from, to), State = FriendLinkState.Pending, RequestedBy = from,
                CreatedUtc = UtcNow(), Source = "fed",
            });
            Persist();
            return FriendResult.Sent;
        }
    }

    /// <summary>A local player's outgoing request to a remote player: a pending row only (never turns mutual here).</summary>
    internal FriendResult AddOutgoing(uint from, string? fromName, uint to, string source)
    {
        if (from == 0 || to == 0 || from == to) return FriendResult.RefusedInvalid;
        lock (_gate)
        {
            PruneExpired();
            SetName(from, fromName);
            if (IsBlockedLocked(from, to)) return FriendResult.RefusedYouBlocked;
            var link = GetLink(from, to);
            if (link != null) return link.State == FriendLinkState.Friends ? FriendResult.AlreadyFriends : FriendResult.AlreadyPending;
            if (CountOutgoing(from) >= MaxOutgoing || CountFriends(from) >= MaxFriends) return FriendResult.RefusedLimit;
            AddLink(new FriendLink
            {
                A = Math.Min(from, to), B = Math.Max(from, to), State = FriendLinkState.Pending, RequestedBy = from,
                CreatedUtc = UtcNow(), LastPlayedUtc = source == "game" ? UtcNow() : null, Source = source == "game" ? "game" : "web",
            });
            Persist();
            return FriendResult.Sent;
        }
    }

    /// <summary>Both homes confirmed: the pending row becomes a friendship (no online tag team: teams stay regional).</summary>
    internal bool FinalizeFriends(uint a, uint b)
    {
        lock (_gate)
        {
            var link = GetLink(a, b);
            if (link == null) return false;
            if (link.State == FriendLinkState.Friends) return true;
            if (CountFriends(a) >= MaxFriends || CountFriends(b) >= MaxFriends) return false;
            link.State = FriendLinkState.Friends;
            link.AcceptedUtc = UtcNow();
            Persist();
            return true;
        }
    }

    internal bool DropLink(uint a, uint b)
    {
        lock (_gate)
        {
            var link = GetLink(a, b);
            if (link == null) return false;
            RemoveLink(link);
            Persist();
            return true;
        }
    }

    /// <summary>State, who asked (pending) and source of the pair's row, or null.</summary>
    internal (FriendLinkState State, uint RequestedBy)? LinkInfo(uint a, uint b)
    {
        lock (_gate) return GetLink(a, b) is { } l ? (l.State, l.RequestedBy) : null;
    }

    /// <summary>Accepted friends of <paramref name="pilot"/> (id, name, since).</summary>
    internal List<(uint Other, string Name, DateTime Since)> FriendsOf(uint pilot)
    {
        lock (_gate)
            return _links.TryGetValue(pilot, out var m)
                ? m.Values.Where(l => l.State == FriendLinkState.Friends)
                    .Select(l => (l.Other(pilot), NameOf(l.Other(pilot)), l.AcceptedUtc ?? l.CreatedUtc)).ToList()
                : new();
    }

    /// <summary>Every pair that involves <paramref name="pilot"/> (other, state, requested by).</summary>
    internal List<(uint Other, FriendLinkState State, uint RequestedBy)> LinksOf(uint pilot)
    {
        lock (_gate)
            return _links.TryGetValue(pilot, out var m) ? m.Values.Select(l => (l.Other(pilot), l.State, l.RequestedBy)).ToList() : new();
    }

    /// <summary>Merge one accepted friendship from another server's list (home move / older per-server lists). Never over a block.</summary>
    internal bool MergeFriendship(uint a, uint b, string? nameB, DateTime? since = null)
    {
        if (a == 0 || b == 0 || a == b) return false;
        lock (_gate)
        {
            if (IsBlockedLocked(a, b) || IsBlockedLocked(b, a)) return false;
            if (CountFriends(a) >= MaxFriends) return false;
            SetName(b, nameB);
            var link = GetLink(a, b);
            if (link != null)
            {
                if (link.State == FriendLinkState.Friends) return false;
                link.State = FriendLinkState.Friends;
                link.AcceptedUtc = since ?? UtcNow();
            }
            else
                AddLink(new FriendLink
                {
                    A = Math.Min(a, b), B = Math.Max(a, b), State = FriendLinkState.Friends, RequestedBy = a,
                    CreatedUtc = since ?? UtcNow(), AcceptedUtc = since ?? UtcNow(), Source = "merge",
                });
            Persist();
            return true;
        }
    }

    internal bool MergeBlock(uint by, uint target)
    {
        if (by == 0 || target == 0 || by == target) return false;
        lock (_gate)
        {
            if (IsBlockedLocked(by, target)) return false;
            AddBlock(new FriendBlock { By = by, Target = target, CreatedUtc = UtcNow(), Source = "merge" });
            if (GetLink(by, target) is { } l) RemoveLink(l);
            Persist();
            return true;
        }
    }

    internal List<uint> BlocksOf(uint by)
    {
        lock (_gate) return _blocks.TryGetValue(by, out var m) ? m.Keys.ToList() : new();
    }

    internal bool IsBlocked(uint by, uint target)
    {
        lock (_gate) return IsBlockedLocked(by, target);
    }

    internal void NoteName(uint pilot, string? name)
    {
        lock (_gate) if (SetName(pilot, name)) Persist();
    }

    // ---------------------------------------------------------------- internals (lock held)

    private FriendOutcome Done(FriendOutcome o, uint by)
    {
        Log?.Invoke($"friends: {by} -> {o.PilotId} {o.Result}{(o.TagTeamCreated ? " (tag team created)" : "")}{(o.DeletedTagCodes.Count > 0 ? $" (deleted {o.DeletedTagCodes.Count} tag team(s))" : "")}");
        return o;
    }

    private void EnsureTeam(FriendLink link, FriendOutcome o)
    {
        if (Tags == null || !AutoTagTeam) return;
        try
        {
            var creator = link.RequestedBy == 0 ? link.A : link.RequestedBy;
            var partner = link.Other(creator);
            var (code, created) = Tags.EnsureJoinedPair(creator, NameOf(creator), partner, NameOf(partner));
            link.TagCode = code;
            o.TagCode = code;
            o.TagTeamCreated = created;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"friends: could not create the online tag team for {link.A}/{link.B}: {ex.Message}");
        }
    }

    private bool SetName(uint pilot, string? name)
    {
        if (pilot == 0) return false;
        var clean = TagInviteStore.CleanName(name);
        if (clean.Length == 0) return false;
        if (_names.TryGetValue(pilot, out var old) && old == clean) return false;
        _names[pilot] = clean;
        return true;
    }

    private FriendLink? GetLink(uint a, uint b) =>
        _links.TryGetValue(a, out var map) && map.TryGetValue(b, out var l) ? l : null;

    private void AddLink(FriendLink l)
    {
        Map(_links, l.A)[l.B] = l;
        Map(_links, l.B)[l.A] = l;
    }

    private void RemoveLink(FriendLink l)
    {
        if (_links.TryGetValue(l.A, out var ma)) { ma.Remove(l.B); if (ma.Count == 0) _links.Remove(l.A); }
        if (_links.TryGetValue(l.B, out var mb)) { mb.Remove(l.A); if (mb.Count == 0) _links.Remove(l.B); }
    }

    private void AddBlock(FriendBlock b)
    {
        if (!_blocks.TryGetValue(b.By, out var mine)) _blocks[b.By] = mine = new Dictionary<uint, FriendBlock>();
        mine[b.Target] = b;
        if (!_blockedBy.TryGetValue(b.Target, out var rev)) _blockedBy[b.Target] = rev = new HashSet<uint>();
        rev.Add(b.By);
    }

    private void RemoveBlock(uint by, uint target)
    {
        if (_blocks.TryGetValue(by, out var mine)) { mine.Remove(target); if (mine.Count == 0) _blocks.Remove(by); }
        if (_blockedBy.TryGetValue(target, out var rev)) { rev.Remove(by); if (rev.Count == 0) _blockedBy.Remove(target); }
    }

    private bool IsBlockedLocked(uint by, uint target) =>
        _blocks.TryGetValue(by, out var mine) && mine.ContainsKey(target);

    private static Dictionary<uint, FriendLink> Map(Dictionary<uint, Dictionary<uint, FriendLink>> d, uint k)
    {
        if (!d.TryGetValue(k, out var m)) d[k] = m = new Dictionary<uint, FriendLink>();
        return m;
    }

    private int CountFriends(uint p) => _links.TryGetValue(p, out var m) ? m.Values.Count(l => l.State == FriendLinkState.Friends) : 0;
    private int CountOutgoing(uint p) => _links.TryGetValue(p, out var m) ? m.Values.Count(l => l.State == FriendLinkState.Pending && l.RequestedBy == p) : 0;
    private int CountIncoming(uint p) => _links.TryGetValue(p, out var m) ? m.Values.Count(l => l.State == FriendLinkState.Pending && l.RequestedBy != p) : 0;

    private FriendCounts CountsLocked(uint p) => new()
    {
        Friends = CountFriends(p),
        Incoming = CountIncoming(p),
        Outgoing = CountOutgoing(p),
        Blocked = _blocks.TryGetValue(p, out var b) ? b.Count : 0,
    };

    private void PruneExpired()
    {
        if (PendingTtl is not { } ttl || ttl <= TimeSpan.Zero) return;
        var now = UtcNow();
        var dead = _links.Values.SelectMany(m => m.Values).Distinct()
            .Where(l => l.State == FriendLinkState.Pending && now - l.CreatedUtc > ttl).ToList();
        if (dead.Count == 0) return;
        foreach (var l in dead) RemoveLink(l);
        Persist();
    }

    private void Persist()
    {
        if (_path == null) return;
        var snap = new Snapshot
        {
            Links = _links.Values.SelectMany(m => m.Values).Distinct().OrderBy(l => l.A).ThenBy(l => l.B).ToList(),
            Blocks = _blocks.Values.SelectMany(m => m.Values).OrderBy(b => b.By).ThenBy(b => b.Target).ToList(),
            Names = new Dictionary<uint, string>(_names),
        };
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(snap, JsonOpts));
        File.Move(tmp, _path, overwrite: true);
    }

    internal string ExportState()
    {
        lock (_gate)
            return JsonSerializer.Serialize(new Snapshot
            {
                Links = _links.Values.SelectMany(m => m.Values).Distinct().ToList(),
                Blocks = _blocks.Values.SelectMany(m => m.Values).ToList(),
                Names = new Dictionary<uint, string>(_names),
            }, JsonOpts);
    }

    internal static FriendStore FromState(string json)
    {
        using var document = JsonDocument.Parse(json);
        foreach (var field in new[] { "version", "links", "blocks", "names" })
            if (!document.RootElement.TryGetProperty(field, out _))
                throw new JsonException("Incomplete friends snapshot.");
        var snapshot = JsonSerializer.Deserialize<Snapshot>(json, JsonOpts)
            ?? throw new JsonException("Missing friends snapshot.");
        if (snapshot.Version != 1 || snapshot.Links is null || snapshot.Blocks is null || snapshot.Names is null)
            throw new JsonException("Unsupported friends snapshot.");
        var store = new FriendStore();
        var pairs = new HashSet<(uint, uint)>();
        foreach (var link in snapshot.Links)
        {
            if (link.A == 0 || link.A >= link.B || !pairs.Add((link.A, link.B)) ||
                !Enum.IsDefined(link.State) || (link.RequestedBy != link.A && link.RequestedBy != link.B))
                throw new JsonException("Conflicting friends links.");
            store.AddLink(link);
        }
        pairs.Clear();
        foreach (var block in snapshot.Blocks)
        {
            if (block.By == 0 || block.Target == 0 || block.By == block.Target ||
                !pairs.Add((block.By, block.Target)) || store.GetLink(block.By, block.Target) is not null)
                throw new JsonException("Conflicting friends blocks.");
            store.AddBlock(block);
        }
        foreach (var (pilot, name) in snapshot.Names) store._names.Add(pilot, name);
        return store;
    }

    private sealed class Snapshot
    {
        public int Version { get; set; } = 1;
        public List<FriendLink> Links { get; set; } = new();
        public List<FriendBlock> Blocks { get; set; } = new();
        public Dictionary<uint, string> Names { get; set; } = new();
    }
}
