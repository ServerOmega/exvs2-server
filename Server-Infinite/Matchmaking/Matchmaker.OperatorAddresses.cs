using nue.protocol.mms;

namespace ServerInfinite.Matchmaking;

public sealed partial class Matchmaker
{
    /// <summary>
    /// A copy of addresses already stored for cabinets that are searching or in a room.
    /// Called only when an operator opens Players online. It does not run from EntryMatching,
    /// CheckMatching, or the relay.
    /// </summary>
    public readonly record struct OperatorSeatAddress(uint PilotId, uint NodeId, string PublicIp, uint PublicPort, string SeenFrom);

    public List<OperatorSeatAddress> CopyOperatorAddresses()
    {
        lock (_gate)
        {
            var byNode = new Dictionary<uint, OperatorSeatAddress>();
            foreach (var unit in _queue)
            {
                for (var i = 0; i < unit.Clients.Count; i++)
                {
                    var client = unit.Clients[i];
                    if (!Unit.IsHuman(client) || client.NodeId == 0) continue;
                    var pilot = i < unit.Players.Count ? unit.Players[i].BanapassportAmId : 0u;
                    unit.SourceByNode.TryGetValue(client.NodeId, out var seen);
                    byNode[client.NodeId] = AddressOf(client, pilot, seen);
                }
            }
            foreach (var track in _rooms.Values)
            {
                foreach (var client in track.Humans)
                {
                    if (client.NodeId == 0 || byNode.ContainsKey(client.NodeId)) continue;
                    track.AmByNode.TryGetValue(client.NodeId, out var pilot);
                    byNode[client.NodeId] = AddressOf(client, pilot, "");
                }
            }
            return byNode.Values.ToList();
        }
    }

    private static OperatorSeatAddress AddressOf(Client client, uint pilot, string? seen)
    {
        var ip = NetDiag.Norm(client.GlobalIpaddress);
        if (ip == "0.0.0.0") ip = "";
        return new OperatorSeatAddress(pilot, client.NodeId, ip, client.GlobalPort, seen ?? "");
    }
}
