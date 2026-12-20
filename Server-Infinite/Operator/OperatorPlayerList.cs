using ServerInfinite.Matchmaking;

namespace ServerInfinite.Operator;

/// <summary>
/// [2026-12-17 operator player list] Who's on, for the operator's Players page. Built from two things the server already
/// keeps: the public player list (PlayerListStatus, cached every few seconds: state, mode, room) and the presence store
/// (name, level, versions, region, since, address). The joined copy is cached for <see cref="CacheSeconds"/>, so however
/// often operators refresh, the matchmaker's lock is taken at most once per few seconds by this page, never per request,
/// and filtering/paging work on the copy.
/// </summary>
public sealed class OperatorPlayerList
{
    public const int CacheSeconds = 3;
    private readonly Func<PlayerListReply> _public;
    private readonly Func<double, List<OperatorPresence>> _presence;
    private readonly Func<double> _clock;
    private readonly object _gate = new();
    private Snapshot? _cached;
    private double _cachedAt = double.NegativeInfinity;

    public sealed record Row(uint PilotId, string Name, string State, string? Mode, string Region, uint Level, uint ClassId, uint Grade,
        string ClientVersion, string GameVersion, string HookKey, string Connection, string? Activity, double OnlineSeconds, string Ip, bool InRoom,
        string ServerId = "", string ServerName = "", bool Remote = false,
        // [2026-12-20 VPN tag] the player's Client said their game traffic goes through a VPN
        bool Vpn = false,
        // [2026-12-20 standing player list tags] false = the player's PC has no working IPv6; "closed" / "changed" router port. Null = no tag.
        bool? Ipv6 = null, string? PortStatus = null);

    public sealed record Snapshot(int Online, int Searching, int InMatch, int Idle, IReadOnlyList<Row> Rows, DateTime BuiltUtc);

    public OperatorPlayerList(Func<PlayerListReply> publicList, Func<double, List<OperatorPresence>> presence, Func<double> clock)
    {
        _public = publicList;
        _presence = presence;
        _clock = clock;
    }

    public OperatorPlayerList(PlayerListStatus list, double ttl, Func<double> clock)
        : this(list.Get, now => list.Presence.OperatorSnapshot(now, ttl), clock) { }

    public Snapshot Get()
    {
        lock (_gate)
        {
            var now = _clock();
            if (_cached is not null && now - _cachedAt < CacheSeconds) return _cached;
            var pub = _public();
            var states = new Dictionary<uint, PlayerListRow>();
            foreach (var r in pub.Players)
                if (r.PilotId != 0) states.TryAdd(r.PilotId, r);
            var rows = new List<Row>();
            foreach (var p in _presence(now))
            {
                states.TryGetValue(p.PilotId, out var st);
                var state = st?.State switch
                {
                    "searching" => st.Room is not null || st.PrivateRoom is not null ? "room" : "searching",
                    "inMatch" => "battle",
                    _ => "idle",
                };
                rows.Add(new Row(p.PilotId, p.Name, state, st?.Mode, p.Region, p.Level, p.ClassId, p.Grade, p.ClientVersion, p.GameVersion,
                    p.HookKey, p.Connection, p.Activity, Math.Max(0, now - p.Since), p.Ip, st?.Room is not null || st?.PrivateRoom is not null, Vpn: p.Vpn,
                    Ipv6: p.Ipv6, PortStatus: p.PortStatus));
            }
            rows.Sort((a, b) => Order(a.State).CompareTo(Order(b.State)) is var c && c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            _cached = new Snapshot(Math.Max(pub.Online, rows.Count), rows.Count(r => r.State is "searching" or "room"), rows.Count(r => r.State == "battle"),
                rows.Count(r => r.State == "idle"), rows, DateTime.UtcNow);
            _cachedAt = now;
            return _cached;
        }
    }

    private static int Order(string s) => s switch { "battle" => 0, "room" => 1, "searching" => 2, _ => 3 };

    /// <summary>Filter and page the cached copy (no locks beyond reading the snapshot).</summary>
    public static (List<Row> Page, int Total) Query(Snapshot s, string? search, string? state, int page, int pageSize)
    {
        IEnumerable<Row> q = s.Rows;
        if (!string.IsNullOrWhiteSpace(state) && state != "all") q = q.Where(r => r.State == state);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var t = search.Trim();
            q = q.Where(r => r.Name.Contains(t, StringComparison.OrdinalIgnoreCase) || r.PilotId.ToString() == t
                             || r.Region.Contains(t, StringComparison.OrdinalIgnoreCase) || r.ClientVersion.Contains(t, StringComparison.OrdinalIgnoreCase)
                             || r.ServerName.Contains(t, StringComparison.OrdinalIgnoreCase));
        }
        var all = q.ToList();
        pageSize = Math.Clamp(pageSize, 10, 200);
        page = Math.Max(0, page);
        return (all.Skip(page * pageSize).Take(pageSize).ToList(), all.Count);
    }
}
