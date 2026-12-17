using System.Globalization;

namespace WebUIInfinite.Shared.Dto.Response;

/// <summary>One player online on this matchmaker. Operator only. No address and no card code.</summary>
public class OnlinePlayerDto
{
    public string Name { get; set; } = "";
    public uint PilotId { get; set; }
    /// <summary>This matchmaker, or the home server of the custom room they are in.</summary>
    public string Place { get; set; } = "";
    public string Status { get; set; } = "";
    /// <summary>Public IPv4 and port the matchmaker has for this cabinet. Empty when they are not in a search or a room.</summary>
    public string PublicAddress { get; set; } = "";
    /// <summary>IPv4 the match request arrived from, when it differs from <see cref="PublicAddress"/>.</summary>
    public string SeenFrom { get; set; } = "";
    /// <summary>IPv6 address and port, when the relay has one. Empty otherwise.</summary>
    public string Ipv6 { get; set; } = "";
}

public class OnlinePlayersResponse
{
    public string ServerName { get; set; } = "";
    public int Online { get; set; }
    public int Searching { get; set; }
    public int InMatch { get; set; }
    public int Matches { get; set; }
    public List<OnlinePlayerDto> Players { get; set; } = new();
}

public class OperatorRoomPersonDto
{
    public uint PilotId { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>A custom room the operator can see. The room code is never included.</summary>
public class OperatorRoomDto
{
    public uint RoomId { get; set; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Mode { get; set; } = "";
    public string Place { get; set; } = "";
    public int Members { get; set; }
    public bool Open { get; set; }
    public List<OperatorRoomPersonDto> People { get; set; } = new();
}

public class OperatorRoomsResponse
{
    public List<OperatorRoomDto> Rooms { get; set; } = new();
}

public class OperatorPeerDto
{
    public string Name { get; set; } = "";
    public string ServerId { get; set; } = "";
    public bool Enabled { get; set; }
    public bool Up { get; set; }
    public bool Paused { get; set; }
    public string Version { get; set; } = "";
    public int RemoteTickets { get; set; }
}

public class OperatorPeersResponse
{
    public bool SharedQueues { get; set; }
    public string ServerId { get; set; } = "";
    public int RemoteTickets { get; set; }
    public int PendingRooms { get; set; }
    public List<OperatorPeerDto> Peers { get; set; } = new();
}

public class OperatorLogLineDto
{
    public string Time { get; set; } = "";
    public string Event { get; set; } = "";
    public string Detail { get; set; } = "";
}

public class OperatorLogsResponse
{
    public string Note { get; set; } = "Recent match events. Card codes and addresses are not in this list.";
    public List<OperatorLogLineDto> Lines { get; set; } = new();
}

/// <summary>Search used by the online-player list on the Ban page.</summary>
public static class OnlinePlayerSearch
{
    public static bool Matches(OnlinePlayerDto player, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var q = query.Trim();
        if (player.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
        if (player.PilotId != 0 && player.PilotId.ToString(CultureInfo.InvariantCulture).Contains(q, StringComparison.Ordinal)) return true;
        if (player.Place.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
        if (player.Status.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
        if (player.PublicAddress.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
        if (player.SeenFrom.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
        if (player.Ipv6.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
