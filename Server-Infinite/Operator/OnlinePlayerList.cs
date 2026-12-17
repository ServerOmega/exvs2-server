using ServerInfinite.Matchmaking;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Operator;

/// <summary>Turns the in-memory player list into operator rows. Pilot ids stay off the public GET /players JSON.</summary>
public static class OnlinePlayerList
{
    public static List<OnlinePlayerDto> From(PlayerListReply reply, string? serverName,
        IReadOnlyDictionary<uint, (string PublicAddress, string SeenFrom, string Ipv6)>? addresses = null)
    {
        var server = string.IsNullOrWhiteSpace(serverName) ? "This server" : serverName.Trim();
        var list = new List<OnlinePlayerDto>(reply.Players.Count);
        foreach (var player in reply.Players)
        {
            var home = First(player.PrivateRoom?.Home, player.Room?.Home);
            var address = default((string PublicAddress, string SeenFrom, string Ipv6));
            if (addresses != null) addresses.TryGetValue(player.PilotId, out address);
            list.Add(new OnlinePlayerDto
            {
                Name = string.IsNullOrWhiteSpace(player.Name) ? "Unnamed" : player.Name!,
                PilotId = player.PilotId,
                Place = string.IsNullOrWhiteSpace(home) ? server : home!,
                Status = StatusOf(player),
                PublicAddress = address.PublicAddress ?? "",
                SeenFrom = address.SeenFrom ?? "",
                Ipv6 = address.Ipv6 ?? "",
            });
        }
        return list;
    }

    /// <summary>Joins matchmaker address copies onto pilot ids. One row per pilot; a later seat with an address wins.</summary>
    public static Dictionary<uint, (string PublicAddress, string SeenFrom, string Ipv6)> AddressesFor(
        IEnumerable<Matchmaker.OperatorSeatAddress> seats, IEnumerable<(uint NodeId, string Address, int Port)>? ipv6)
    {
        var v6 = new Dictionary<uint, string>();
        if (ipv6 != null)
        {
            foreach (var row in ipv6)
            {
                if (row.NodeId == 0 || string.IsNullOrEmpty(row.Address)) continue;
                v6[row.NodeId] = "[" + row.Address + "]:" + row.Port;
            }
        }
        var map = new Dictionary<uint, (string, string, string)>();
        foreach (var seat in seats)
        {
            if (seat.PilotId == 0) continue;
            var pub = seat.PublicIp.Length == 0 ? "" : seat.PublicPort == 0 ? seat.PublicIp : seat.PublicIp + ":" + seat.PublicPort;
            var seen = seat.SeenFrom;
            if (seen.Length > 0 && (pub == seen || pub.StartsWith(seen + ":", StringComparison.Ordinal))) seen = "";
            v6.TryGetValue(seat.NodeId, out var ip6);
            if (pub.Length == 0 && seen.Length == 0 && string.IsNullOrEmpty(ip6) && map.ContainsKey(seat.PilotId)) continue;
            map[seat.PilotId] = (pub, seen, ip6 ?? "");
        }
        return map;
    }

    public static string StatusOf(PlayerListRow player)
    {
        var state = player.State switch
        {
            "searching" => player.Waiting == true ? "Waiting for a match" : "Searching",
            "inMatch" => "In a match",
            _ => player.Activity switch
            {
                "menu" => "In the menu",
                "practice" or "training" => "Practice",
                "offline" => "Offline mode",
                _ => "Online",
            },
        };
        if (!string.IsNullOrWhiteSpace(player.Mode)) state += " · " + player.Mode;
        return state;
    }

    private static string? First(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) ? a : !string.IsNullOrWhiteSpace(b) ? b : null;
}
