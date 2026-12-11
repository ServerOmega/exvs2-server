using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-11 dead-room release] Cross-server Mix rooms hosted on a peer, two or three local cabs each: on a home server every
// ticket is committed with its own Room object and the room is tracked from the first one only, so the room's local humans were
// just the first ticket's cab. The room was let go when that one cab had searched again three times, and the other local cabs,
// still attached to the room and only polling, were handed the dead room again until their unit expired (one sat on Stand by
// for over two minutes). These tests drive the home side directly: reserve and commit each ticket of one room, search again, poll.
public class ReleaseDeadRoomTests
{
    private const uint Mix = 23;
    private const uint A = 3001, B = 3002;
    private const uint X1 = 9001, X2 = 9002;     // two cabs of the host's own server (nodes of that server)
    private const string HostId = "srv1-zzhost0000000000000";
    private const string Offer = "offer-0001";
    private const uint RoomId = 0x80000010u;

    private static Client Cl(uint node)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"PCB{node}", LocId = "JPN0JPN1", PrefCode = 1, GlobalIpaddress = $"203.0.113.{node % 250}",
            LocalIpaddress = $"192.168.1.{node % 250}", LocalPort = 48001, GlobalPort = 48001,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private static Request.EntryMatching Entry(uint node, uint apply)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cl(node), MatchingTimeout = 150, SeqNum = 1, CreateRoomFlag = 1,
            Myplayer = new Player { BanapassportAmId = node },
            World = new World { MuchaGameId = "GIB1", Version = 106547, WorldId = Mix }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 3 });
        return e;
    }

    /// <summary>A home server with two local solo cabs (A, B) that a peer host matched with two of its own cabs.</summary>
    private sealed class Home
    {
        public readonly Matchmaker Mm;
        public readonly List<string> Log = new();
        public double T = 100;
        private readonly Dictionary<uint, uint> _apply = new();

        public Home(int release = 3)
        {
            Mm = new Matchmaker(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
            {
                StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3, NoCpuPartner = true,
                RoomEndLog = true, RematchCooldownSeconds = 30, BenchSeconds = 0, RoomFailSeconds = 60,
                CrossRoomReleaseReentries = release,
                FedEnabled = true, FedSelfId = "srv1-bbhome00000000000000", CrossAfterSeconds = 0,
                Log = Log.Add,
            };
        }

        public void Search(uint node, double at)
        {
            _apply[node] = _apply.GetValueOrDefault(node) + 1;
            Assert.Equal(ErrorCode.Success, Mm.Entry(Entry(node, _apply[node]), at));
        }

        /// <summary>A and B search, the host reserves and commits one ticket for each (one Room object per ticket), and both fetch the room.</summary>
        public void Commit()
        {
            Search(A, T);
            Search(B, T);
            var tickets = Mm.ExportTickets(T);
            Assert.Equal(2, tickets.Count);
            foreach (var t in tickets) Assert.Equal(ReserveAnswer.Ack, Mm.ReserveTicket(t.TicketId, Offer, HostId, T + 0.2));
            var roster = new List<Matchmaker.RoomClient>
            {
                new(0, Cl(A)), new(0, Cl(B)), new(1, Cl(X1)), new(1, Cl(X2)),
            };
            foreach (var t in tickets)
                Assert.True(Mm.CommitTicket(t.TicketId, Offer, HostId, RoomId, roster, T + 0.4), string.Join("\n", Log.TakeLast(20)));
            Assert.Equal(RoomId, Mm.Check(A, T + 1).Room?.RoomId);
            Assert.Equal(RoomId, Mm.Check(B, T + 1).Room?.RoomId);
        }
    }

    [Fact]
    public void Release_names_every_local_cab_and_frees_the_one_that_only_polls()
    {
        var h = new Home();
        h.Commit();
        var t = h.T;
        // B searches again three times; A (committed first) is the last to give up
        h.Search(B, t + 6);
        h.Search(A, t + 6.5);
        h.Search(B, t + 13.5);
        h.Search(A, t + 14);
        h.Search(B, t + 21);
        Assert.DoesNotContain(h.Log, l => l.Contains("release-dead-room"));
        // B still holds the room for its polls while A has not given up
        Assert.Equal(RoomId, h.Mm.Check(B, t + 21.2).Room?.RoomId);
        h.Search(A, t + 21.5);

        var line = Assert.Single(h.Log, l => l.Contains("release-dead-room"));
        Assert.Contains($"room={RoomId}", line);
        Assert.Contains($"{A}", line);
        Assert.Contains($"{B}", line);

        // B did not search again after the release: its next poll is MATCH_CANCELED at once (not the dead room)
        var poll = h.Mm.Check(B, t + 22);
        Assert.Equal(ErrorCode.MatchCanceled, poll.Code);
        Assert.Null(poll.Room);
        // it searches again normally and is not handed the dead room
        h.Search(B, t + 23);
        var next = h.Mm.Check(B, t + 24);
        Assert.Equal(ErrorCode.Success, next.Code);
        Assert.NotEqual(RoomId, next.Room?.RoomId);
        // the cab whose search let the room go searches on with its own entry
        var a = h.Mm.Check(A, t + 24);
        Assert.Equal(ErrorCode.Success, a.Code);
        Assert.NotEqual(RoomId, a.Room?.RoomId);
    }

    [Fact]
    public void Room_is_kept_while_another_local_cab_of_it_has_searched_fewer_times()
    {
        var h = new Home();
        h.Commit();
        var t = h.T;
        // A (committed first) searches three times, B only twice: B has not given up, so the room is kept
        h.Search(A, t + 6);
        h.Search(B, t + 6.5);
        h.Search(A, t + 13.5);
        h.Search(B, t + 14);
        h.Search(A, t + 21);
        Assert.DoesNotContain(h.Log, l => l.Contains("release-dead-room"));
        Assert.Equal(RoomId, h.Mm.Check(B, t + 21.5).Room?.RoomId);

        // B's third search lets the room go and frees A, which only polls
        h.Search(B, t + 22);
        Assert.Single(h.Log, l => l.Contains("release-dead-room"));
        Assert.Equal(ErrorCode.MatchCanceled, h.Mm.Check(A, t + 22.5).Code);
    }
}
