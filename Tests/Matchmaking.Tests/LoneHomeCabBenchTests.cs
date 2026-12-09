using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

// Dec 9 overnight: one Paris cab (port mapping failed) was in 15 cross-server rooms hosted elsewhere and dropped out of 14 of
// them. On its home server it was the only local human in each room, so the local judge ("a room with a single local human is
// never judged, the culprit could be a remote cab") never counted it. These tests drive the HOME side directly (reserve, commit,
// fetch, re-entry) and check the BenchLoneHomeCabs rule: counted only for a failed or shared/CGNAT port mapping, strikes 3,
// strictly longer than every other human's run in the room (ties skip).
public class LoneHomeCabBenchTests
{
    private const uint Mix = 23;
    private const uint Me = 3001;                       // this server's cab
    private const string HostId = "srv1-zzhost000000000000";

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

    private static PortMapInfo Map(string state, string? via = null, bool mapped = true) =>
        new(state, via, new[] { new PortMapPort(48001, mapped ? 48001 : 0, mapped) });

    private sealed class Home
    {
        public readonly Matchmaker Mm;
        public readonly List<string> Log = new();
        public PortMapInfo? Reported;
        public double T = 100;
        private uint _apply, _room = 0x80000000u + 100, _offer;

        public Home(bool lone = true, PortMapInfo? reported = null)
        {
            Reported = reported;
            Mm = new Matchmaker(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
            {
                StaleAfter = 1e6, MaxFillWait = 3, NoCpuPartner = true, RoomEndLog = true,
                BenchSeconds = 600, BenchStrikes = 3, BenchWindowSeconds = 1800, RoomFailSeconds = 60, LogRoomFailNet = true,
                BenchRemoteCabs = true, BenchLoneHomeCabs = lone, CrossRoomReleaseReentries = 0,
                FedEnabled = true, FedSelfId = "srv1-bbhome0000000000000", CrossAfterSeconds = 0,
                PortMapOf = am => am == Me ? Reported : null,
                Log = Log.Add,
            };
        }

        public void Search() => Assert.Equal(ErrorCode.Success, Mm.Entry(Entry(Me, ++_apply), T));

        /// <summary>Our cab searches; a host elsewhere reserves it and commits a 4-human room with these three other cabs.</summary>
        public Matchmaker.Room? Placed(uint[] others)
        {
            T += 100;
            Mm.Cancel(Me, T);
            Search();
            var tix = Mm.ExportTickets(T);
            if (tix.Count == 0) return null;
            var offer = $"offer{++_offer:D6}-0000";
            Assert.Equal(ReserveAnswer.Ack, Mm.ReserveTicket(tix[0].TicketId, offer, HostId, T + 0.1));
            var roster = new List<Matchmaker.RoomClient> { new(0, Cl(Me)) };
            for (var i = 0; i < others.Length; i++) roster.Add(new(i < 1 ? 0u : 1u, Cl(others[i])));
            Assert.True(Mm.CommitTicket(tix[0].TicketId, offer, HostId, ++_room, roster, T + 0.2));
            var r = Mm.Check(Me, T + 1);
            return r.Room;
        }

        /// <summary>The load never finishes: our cab searches again ~35 s after the match.</summary>
        public void Fail(params uint[] others)
        {
            Assert.NotNull(Placed(others));
            T += 35;
            Search();
        }

        /// <summary>The room plays: our cab comes back after 100 s.</summary>
        public void Play(params uint[] others)
        {
            Assert.NotNull(Placed(others));
            T += 100;
            Search();
        }

        public bool Has(string text) => Log.Any(l => l.Contains(text));
    }

    private static readonly uint[] P1 = { 4001, 4002, 4003 }, P2 = { 4011, 4012, 4013 }, P3 = { 4021, 4022, 4023 };

    [Fact]
    public void Config_defaults()
    {
        Assert.True(new OnlineMatchingConfigurations().BenchLoneHomeCabs);
        Assert.False(new Matchmaker(3, true, 15, 1).BenchLoneHomeCabs);
    }

    [Theory]
    [InlineData("shared", "UPnP")]
    [InlineData("failed", null)]
    public void Lone_failing_cab_with_bad_port_mapping_is_benched_after_three_strikes(string state, string? via)
    {
        var h = new Home(reported: Map(state, via, mapped: state == "shared"));
        h.Fail(P1);
        h.Fail(P2);
        Assert.False(h.Has("BENCH add"));
        Assert.Equal(2, h.Log.Count(l => l.StartsWith("BENCH lone")));
        h.Fail(P3);                  // third failed room in a row, the others differ every time: this cab is the common factor
        var add = Assert.Single(h.Log, l => l.StartsWith("BENCH add"));
        Assert.Contains("lone cab of this server", add);
        Assert.Contains("BenchLoneHomeCabs", add);
        Assert.Contains("port mapping " + state + (via != null ? "/" + via : ""), add);
        Assert.Contains("3 failed rooms in a row", add);
        Assert.Contains("held out of matching for 600s", add);
        Assert.Equal(1, h.Mm.LoneBenchCount);
        // held out of matching: waiting practice, and never offered to another server
        h.T += 100;
        h.Search();
        Assert.True(h.Has("BENCH hold cab="));
        Assert.Empty(h.Mm.ExportTickets(h.T));
    }

    [Theory]
    [InlineData("mapped", "UPnP")]
    [InlineData("working", null)]
    [InlineData("mapped", "PCP")]
    public void Lone_cab_whose_mapping_worked_is_never_benched_this_way(string state, string? via)
    {
        var h = new Home(reported: Map(state, via));
        h.Fail(P1); h.Fail(P2); h.Fail(P3); h.Fail(P1); h.Fail(P2); h.Fail(P3);
        Assert.False(h.Has("BENCH add"));
        Assert.False(h.Has("BENCH lone"));
        Assert.Equal(0, h.Mm.BenchCount);
        Assert.Contains(h.Log, l => l.StartsWith("ROOM-FAIL"));   // the failures are still logged, as before
    }

    [Fact]
    public void Lone_cab_without_a_port_mapping_report_is_never_benched_this_way()
    {
        var h = new Home(reported: null);
        h.Fail(P1); h.Fail(P2); h.Fail(P3); h.Fail(P1);
        Assert.False(h.Has("BENCH add"));
        Assert.False(h.Has("BENCH lone"));
    }

    [Fact]
    public void Partial_mapping_counts_only_when_this_cabs_port_is_closed()
    {
        var open = new Home(reported: new PortMapInfo("partial", "UPnP", new[] { new PortMapPort(48001, 48001, true), new PortMapPort(48002, 0, false) }));
        open.Fail(P1); open.Fail(P2); open.Fail(P3);
        Assert.False(open.Has("BENCH add"));
        var closed = new Home(reported: new PortMapInfo("partial", "UPnP", new[] { new PortMapPort(48001, 0, false), new PortMapPort(48002, 48002, true) }));
        closed.Fail(P1); closed.Fail(P2); closed.Fail(P3);
        Assert.True(closed.Has("BENCH add"));
    }

    [Fact]
    public void Ties_still_skip_the_same_other_cabs_failing_with_it_every_time()
    {
        var h = new Home(reported: Map("shared", "UPnP"));
        h.Fail(P1); h.Fail(P1); h.Fail(P1);          // the same three cabs in all three failed rooms: equal runs, nobody is blamed
        Assert.False(h.Has("BENCH add"));
        var skip = Assert.Single(h.Log, l => l.StartsWith("BENCH skip"));
        Assert.Contains("lone cab of this server", skip);
        Assert.Contains("is at 3", skip);
        h.Fail(P1);                                  // 4 and 4: still a tie
        Assert.False(h.Has("BENCH add"));
        h.Fail(P2);                                  // new faces, the cab alone is at 5: now it is the common factor
        Assert.True(h.Has("BENCH add"));
    }

    [Fact]
    public void A_room_that_plays_through_ends_the_run()
    {
        var h = new Home(reported: Map("failed", mapped: false));
        h.Fail(P1); h.Fail(P2);
        h.Play(P3);                                  // ends the run
        h.Fail(P1); h.Fail(P2);
        Assert.False(h.Has("BENCH add"));
        h.Fail(P3);
        Assert.True(h.Has("BENCH add"));
    }

    [Fact]
    public void Runs_are_forgotten_after_the_window()
    {
        var h = new Home(reported: Map("failed", mapped: false));
        h.Fail(P1); h.Fail(P2);
        h.T += 1900;
        h.Fail(P3);
        Assert.False(h.Has("BENCH add"));
    }

    [Fact]
    public void Switched_off_by_config_nothing_is_counted()
    {
        var h = new Home(lone: false, reported: Map("shared", "UPnP"));
        h.Fail(P1); h.Fail(P2); h.Fail(P3); h.Fail(P1);
        Assert.False(h.Has("BENCH add"));
        Assert.False(h.Has("BENCH lone"));
        Assert.Equal(0, h.Mm.LoneBenchCount);
    }

    [Fact]
    public void Bench_off_means_the_rule_is_off_too()
    {
        var h = new Home(reported: Map("shared", "UPnP"));
        h.Mm.BenchSeconds = 0;
        h.Fail(P1); h.Fail(P2); h.Fail(P3);
        Assert.False(h.Has("BENCH"));
    }

    [Fact]
    public void The_benched_cab_is_released_after_the_hold()
    {
        var h = new Home(reported: Map("shared", "UPnP"));
        h.Fail(P1); h.Fail(P2); h.Fail(P3);
        Assert.True(h.Has("BENCH add"));
        h.T += 650;
        h.Mm.Cancel(Me, h.T);
        h.Search();
        h.Mm.Check(Me, h.T + 1);
        Assert.True(h.Has("BENCH release cab="), string.Join("\n", h.Log.TakeLast(8)));
    }

    [Fact]
    public void Test_bypass_is_off_by_default()
    {
        Assert.False(new OnlineMatchingConfigurations().BenchLoneTestBypass);
        Assert.False(new Matchmaker(3, true, 15, 1).BenchLoneTestBypass);
    }

    [Fact]
    public void Test_bypass_counts_a_mapped_lone_cab_and_ignores_the_tie()
    {
        var h = new Home(reported: Map("mapped", "UPnP"));
        h.Mm.BenchLoneTestBypass = true;
        h.Fail(P1); h.Fail(P1); h.Fail(P1);          // same three others every time: a tie, and a mapping that worked
        var add = Assert.Single(h.Log, l => l.StartsWith("BENCH add"));
        Assert.Contains("BenchLoneHomeCabs", add);
        Assert.Contains("test bypass", add);
        Assert.True(h.Has("BENCH test"));
    }
}
