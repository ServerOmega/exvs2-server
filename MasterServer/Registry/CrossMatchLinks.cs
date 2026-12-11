using Exvs2.Master.Protocol;

namespace Exvs2.Master.Registry;

/// <summary>
/// [2026-12-08 cross-match links] Which listed servers cross-match with each other, for the server list. Each matchmaker
/// sends the federation ids of the peers it can reach right now in its heartbeat (<see cref="HeartbeatRequest.FedLinks"/>); two
/// servers are linked only when BOTH list each other. A one-sided link (one operator hasn't added the other, or the link is
/// down on one side) is not a link. Linked servers form connected groups; a server's group is the lowest list id in it.
/// Pure and deterministic: the same input always gives the same groups, whatever order the servers come in.
/// </summary>
public static class CrossMatchLinks
{
    public const int MaxLinksPerServer = 64, IdMax = 80;

    /// <summary>One server as the master knows it: its list id, the federation id from its self-signed descriptor (null =
    /// none) and the peers it reported (null = it didn't say, e.g. an older server).</summary>
    public sealed record Node(string Id, string? FedId, IReadOnlyCollection<string>? Links);

    /// <summary>A reported peer id, cleaned: only the id shape federation uses ("srv1-" and URL-safe characters).</summary>
    public static List<string> CleanLinks(IEnumerable<string>? raw) =>
        (raw ?? Array.Empty<string>())
            .Select(s => (s ?? "").Trim())
            .Where(s => s.Length is > 5 and <= IdMax && s.StartsWith("srv1-", StringComparison.Ordinal) && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            .Distinct(StringComparer.Ordinal).Take(MaxLinksPerServer).ToList();

    /// <summary>List id -> link info. A server that didn't report links (or whose federation id two servers claim) is missing
    /// from the result: "unknown", not "linked to nothing".</summary>
    public static Dictionary<string, CrossMatchInfo> Compute(IEnumerable<Node> nodes)
    {
        var all = nodes.Where(n => n.Id.Length > 0).GroupBy(n => n.Id, StringComparer.Ordinal).Select(g => g.First()).ToList();
        // a federation id claimed by two servers can't be trusted for either of them
        var claimed = all.Where(n => n.FedId is { Length: > 0 }).GroupBy(n => n.FedId!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        string? Fed(Node n) => n.FedId is { Length: > 0 } f && claimed[f].Count == 1 ? f : null;

        var reporting = all.Where(n => n.Links is not null).ToList();
        var byFed = new Dictionary<string, Node>(StringComparer.Ordinal);
        foreach (var n in reporting) if (Fed(n) is { } f) byFed[f] = n;

        var direct = reporting.ToDictionary(n => n.Id, _ => new SortedSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (var a in reporting)
        {
            if (Fed(a) is not { } fa) continue;
            foreach (var l in a.Links!)
            {
                if (!byFed.TryGetValue(l, out var b) || b.Id == a.Id) continue;
                if (b.Links!.Contains(fa, StringComparer.Ordinal)) { direct[a.Id].Add(b.Id); direct[b.Id].Add(a.Id); }
            }
        }

        var result = new Dictionary<string, CrossMatchInfo>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in reporting.OrderBy(n => n.Id, StringComparer.Ordinal))
        {
            if (!seen.Add(n.Id)) { continue; }
            var comp = new List<string> { n.Id };
            for (var i = 0; i < comp.Count; i++)
                foreach (var m in direct[comp[i]]) if (seen.Add(m)) comp.Add(m);
            var group = comp.Count > 1 ? comp.Min(StringComparer.Ordinal)! : "";
            foreach (var id in comp) result[id] = new CrossMatchInfo { Group = group, With = direct[id].ToList() };
        }
        return result;
    }
}
