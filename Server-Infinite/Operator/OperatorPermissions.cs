namespace ServerInfinite.Operator;

/// <summary>
/// [2026-12-17 server accounts] What an operator account may do. The admin role has every permission plus account
/// management (and the "access from this PC" switch); an operator has only the permissions an admin ticked. Each name
/// maps to existing operator pages and APIs, and the server checks it on every request (hiding a button is never the
/// gate). docs/SERVER-ACCOUNTS.md has the full map.
/// </summary>
public static class OperatorPermissions
{
    /// <summary>Settings page and setup wizard: server name, region, matchmaking server, server list, connection filter,
    /// game settings, online tag secret, images folder (ui/operator/settings, setup, servers, use-server, tag-secret,
    /// images) and checking LAN servers in the server browser.</summary>
    public const string Settings = "settings";

    /// <summary>Game folders: add or change the cabs' game folders on the server PC and browse its folders (ui/operator/games).</summary>
    public const string GameFolders = "games";

    /// <summary>Bans and timeouts (ui/operator/moderation). IP bans also need <see cref="PlayerIps"/>.</summary>
    public const string Moderation = "moderation";

    /// <summary>See player IP addresses (IP bans in the moderation list; adding or removing an IP ban).</summary>
    public const string PlayerIps = "player_ips";

    /// <summary>LM hub catalog and the managed hub (ui/operator/lmhub).</summary>
    public const string LmHub = "lmhub";

    /// <summary>Master server listing, region lookup and publish (ui/operator/master).</summary>
    public const string MasterList = "masterlist";

    /// <summary>Tag keys and invites (ui/operator/tag-keys).</summary>
    public const string TagKeys = "tagkeys";

    /// <summary>Federation match log counts and chain check (ui/operator/matchlog).</summary>
    public const string MatchLog = "matchlog";

    /// <summary>[2026-12-17 operator player list] See who's on: the online counter, the player list and player profiles
    /// (ui/operator/players).</summary>
    public const string Players = "players";

    /// <summary>Manage players from the list: stop a player's matchmaking search (ui/operator/players/{id}/cancel-search).
    /// Bans and timeouts from the list use <see cref="Moderation"/>.</summary>
    public const string PlayersManage = "players_manage";

    /// <summary>[2026-12-17 all options] See every server option on the All options page (secrets show only "set").</summary>
    public const string ConfigView = "config_view";
    /// <summary>Change matchmaking options (online matching, rooms, filters, federation, player list, friends, tags...).</summary>
    public const string ConfigMatchmaking = "config_matchmaking";
    /// <summary>Change LM options (LM hub, LM browser and server browser, game folders).</summary>
    public const string ConfigLm = "config_lm";
    /// <summary>Change card server options (game settings, logs and the other general options).</summary>
    public const string ConfigCard = "config_card";
    /// <summary>Restart the server (so saved options that need a restart take effect).</summary>
    public const string Restart = "restart";

    /// <summary>[2026-12-17 management] Dashboard home page: health, players, rooms, matches per hour, recent errors, checks.</summary>
    public const string Dashboard = "dashboard";
    /// <summary>Log manager: live log tail and search, error list. Log bundle download.</summary>
    public const string Logs = "logs";
    /// <summary>Update manager: see the running version, staged signed updates and update history.</summary>
    public const string Updates = "updates";
    /// <summary>Config backup and change history: download server.json, restore it, revert to an earlier copy.</summary>
    public const string Backups = "backups";
    /// <summary>Maintenance: drain mode, restart when battles finish, the auto-restart schedule.</summary>
    public const string Maintenance = "maintenance";
    /// <summary>Federation overview: peers, their state and federation settings (read-only).</summary>
    public const string Federation = "federation";
    /// <summary>Security page: own sessions, sign out everywhere, two-factor sign-in.</summary>
    public const string Security = "security";
    /// <summary>[#30] Cards page: find a card and see it.</summary>
    public const string Cards = "cards";
    /// <summary>[#30] Cards page: edit, lock, delete or import a card.</summary>
    public const string CardsManage = "cards_manage";

    /// <summary>Every permission an admin can give an operator, in the order the Accounts page lists them.</summary>
    public static readonly IReadOnlyList<string> All = new[] { Players, PlayersManage, Moderation, PlayerIps, Settings, GameFolders, LmHub, MasterList, TagKeys, MatchLog, ConfigView, ConfigMatchmaking, ConfigLm, ConfigCard, Restart, Dashboard, Logs, Updates, Backups, Maintenance, Federation, Security, Cards, CardsManage };

    public static bool IsKnown(string? p) => p is not null && All.Contains(p);

    /// <summary>Known names only, no duplicates, in <see cref="All"/> order. Unknown names are dropped.</summary>
    public static List<string> Normalize(IEnumerable<string>? permissions)
    {
        var set = new HashSet<string>(permissions?.Select(p => (p ?? "").Trim().ToLowerInvariant()) ?? Enumerable.Empty<string>());
        return All.Where(set.Contains).ToList();
    }
}

/// <summary>[2026-12-17 management] Ready-made permission sets for the Accounts page.</summary>
public static class OperatorRolePresets
{
    public static readonly IReadOnlyDictionary<string, string[]> All = new Dictionary<string, string[]>
    {
        ["moderator"] = new[] { OperatorPermissions.Dashboard, OperatorPermissions.Players, OperatorPermissions.PlayersManage, OperatorPermissions.Moderation },
        ["viewer"] = new[] { OperatorPermissions.Dashboard, OperatorPermissions.Players, OperatorPermissions.ConfigView, OperatorPermissions.Updates, OperatorPermissions.Federation },
    };
}
