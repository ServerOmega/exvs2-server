using ServerInfinite.Matchmaking;
using WebUIInfinite.Shared.Dto.Response;

namespace ServerInfinite.Operator;

/// <summary>Turns the in-memory player list into operator rows. Pilot ids stay off the public GET /players JSON.</summary>
public static class OnlinePlayerList
{
    public static List<OnlinePlayerDto> From(PlayerListReply reply, string? serverName)
    {
        var server = string.IsNullOrWhiteSpace(serverName) ? "This server" : serverName.Trim();
        var list = new List<OnlinePlayerDto>(reply.Players.Count);
        foreach (var player in reply.Players)
        {
            var home = First(player.PrivateRoom?.Home, player.Room?.Home);
            list.Add(new OnlinePlayerDto
            {
                Name = string.IsNullOrWhiteSpace(player.Name) ? "Unnamed" : player.Name!,
                PilotId = player.PilotId,
                Place = string.IsNullOrWhiteSpace(home) ? server : home!,
                Status = StatusOf(player),
            });
        }
        return list;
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
