using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>
/// [2026-11-23 result-fixes] Live bug replay: a 2v2 on three federated matchmakers, then the winners continue as a
/// tag team listed under the team-home gid while one cab still claims on its real home. After the fix: 4/4 verdict,
/// class-team board (not the Client-supplied class-solo), one entry per player, and the new rows appear (provisional
/// when under MinMatches).
/// </summary>
public sealed class ContinuedTeamClaimTests : IDisposable
{
    private const uint ClassSolo = 13, ClassTeam = 14;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "result-fixes-sim-" + Guid.NewGuid().ToString("n"));
    private double _offset;
    private DateTimeOffset Utc() => DateTimeOffset.UtcNow.AddSeconds(_offset);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static PlayerConn Wired() => new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 };

    private sealed class Home
    {
        public FedServer S = null!;
        public FedResultWatch W = null!;
        public ConfirmedLeaderboard L = null!;
        public LeaderboardStore Board = null!;
        public long Gen = 1;
    }

    private static string Key(uint pilot) => (pilot.ToString("x") + new string('b', 32))[..32];

    private Home Attach(FedServer s)
    {
        var cfg = new FedMatchLogConfigurations { Enabled = true, ClaimWindowHours = 1, ForwardClaims = true };
        s.Cfg.MatchLog = cfg;
        var dir = Path.Combine(_root, s.Name);
        Directory.CreateDirectory(dir);
        var l = new ConfirmedLeaderboard(Path.Combine(dir, "ledger.json"), new ConfirmedLeaderboard.Options { PendingSeconds = 2 * 3600 }, Utc);
        var board = new LeaderboardStore(Path.Combine(dir, "lb.json"))
        {
            MinMatches = 5, ShowProvisional = true, MinSubmitInterval = TimeSpan.Zero,
        };
        Assert.True(l.Activate(board.RawRows()));
        board.Gate = l;
        var w = new FedResultWatch(new FedMatchLog(Path.Combine(dir, "log"), s.Key, cfg, Utc), s.Key, cfg, Utc)
        {
            Ledger = l, WatchLocalRooms = true,
        };
        s.Node.Watch = w;
        return new Home { S = s, W = w, L = l, Board = board };
    }

    private static LeaderboardRowRef Row(Home h, uint pilot, string board) => new((uint)h.S.Block, Key(pilot), board);

    private void Snap(Home h, params (uint Pilot, uint SoloW, uint SoloL, uint TeamW, uint TeamL)[] cards)
    {
        var entries = cards.Select(c => new LeaderboardEntryIn
        {
            Key = Key(c.Pilot), PilotId = c.Pilot, Name = "P" + c.Pilot,
            ClassSolo = (c.SoloW + c.SoloL) > 0 ? new LeaderboardStats { Wins = c.SoloW, Losses = c.SoloL, ClassId = 1, Rate = 1500, Grade = 1 } : null,
            ClassTeam = (c.TeamW + c.TeamL) > 0 ? new LeaderboardStats { Wins = c.TeamW, Losses = c.TeamL, ClassId = 1, Rate = 1500, Grade = 1 } : null,
        }).ToList();
        var r = h.Board.Submit(new LeaderboardSubmission
        {
            ServerId = (uint)h.S.Block, GeneratedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + h.Gen++,
            Full = true, Entries = entries,
        });
        Assert.True(r.Ok, r.Error);
    }

    private static IEnumerable<LeaderboardRow> Visible(Home h, string board)
    {
        var p = h.Board.Board(board);
        return p.Rows.Concat(p.Provisional);
    }

    [Fact]
    public void PreferCrossServerHumans_RaisesFillWhenCrossIsAtLeastFill()
    {
        Assert.Equal(15, FederationFillPolicy.PreferCrossServerHumans(15, true, 10, out var raised));
        Assert.False(raised);
        Assert.Equal(3, FederationFillPolicy.PreferCrossServerHumans(3, false, 10, out raised));
        Assert.False(raised);
        var fill = FederationFillPolicy.PreferCrossServerHumans(3, true, 10, out raised);
        Assert.True(raised);
        Assert.Equal(15, fill);   // Cross 10 + 5; same as the code default
        Assert.Equal(15, FederationFillPolicy.PreferCrossServerHumans(10, true, 10, out _));
    }

    [Fact]
    public void CanonicalGid_MapsSamePilotUnderADifferentHome_AndRefusesAmbiguousOrMissing()
    {
        var gids = new[] { "taipei/2840", "taipei/1130", "la/111", "paris/333" };
        Assert.Equal("taipei/2840", FedResultWatch.CanonicalGid(gids, "la/2840"));
        Assert.Equal("taipei/2840", FedResultWatch.CanonicalGid(gids, "taipei/2840"));
        Assert.Null(FedResultWatch.CanonicalGid(gids, "la/9999"));
        Assert.Null(FedResultWatch.CanonicalGid(new[] { "taipei/2840", "paris/2840" }, "la/2840"));
        Assert.Equal(2840u, FedResultWatch.PilotOfGid("taipei/2840"));
    }

    [Fact]
    public async Task Match1ThenContinuedTagTeam_ThreeFederatedServers_FourOfFour_CorrectBoard_OneEntry_RowsAppear()
    {
        var world = new FedWorld();
        var laS = world.Add("la", 101);
        var parisS = world.Add("paris", 202);
        var taipeiS = world.Add("taipei", 303);
        world.Start();
        var la = Attach(laS);
        var paris = Attach(parisS);
        var taipei = Attach(taipeiS);
        var homes = new[] { la, paris, taipei };

        // -------- match 1: class-solo 2v2 across the three servers --------
        var eLa1 = world.Enter(laS, ClassSolo, Wired());
        var eLa2 = world.Enter(laS, ClassSolo, Wired());
        var eParis = world.Enter(parisS, ClassSolo, Wired());
        var eTaipei = world.Enter(taipeiS, ClassSolo, Wired());
        await world.Pump(6);
        var room1 = world.Room(laS, eLa1.Node) ?? world.Room(parisS, eParis.Node) ?? world.Room(taipeiS, eTaipei.Node);
        Assert.NotNull(room1);
        Assert.True(Matchmaker.IsFedRoomId(room1!.RoomId));
        await world.Pump(2);

        Home HomeOf(uint am) => am == eLa1.Am || am == eLa2.Am ? la : am == eParis.Am ? paris : taipei;
        var cabs1 = new[] { eLa1, eLa2, eParis, eTaipei }
            .Select(e =>
            {
                var rc = room1.Clients.Single(c => c.Client.NodeId == e.Node);
                return (H: HomeOf(e.Am), e.Am, Team: rc.GroupId, e.Node);
            }).ToList();
        foreach (var c in cabs1)
            c.H.S.Node.ResultSaved(c.Am, room1.RoomId, c.Team == 0, "h1", Row(c.H, c.Am, LeaderboardBoards.ClassSolo));
        await world.Pump(4);

        Assert.Equal(1, homes.Sum(h => h.W.VerifiedCount));
        Assert.Equal(0, homes.Sum(h => h.W.DisputedCount));
        Assert.Equal(4, homes.Sum(h => h.L.PublishedCount));
        Assert.Equal(3, homes.Select(h => h.S.Name).Distinct().Count());
        foreach (var h in homes)
            Snap(h, cabs1.Where(c => c.H == h)
                .Select(c => (c.Am, c.Team == 0 ? 1u : 0u, c.Team == 0 ? 0u : 1u, 0u, 0u)).ToArray());
        var soloVisible = homes.SelectMany(h => Visible(h, LeaderboardBoards.ClassSolo)).ToList();
        Assert.Equal(4, soloVisible.Count);
        Assert.All(soloVisible, r => Assert.True(r.Matches < 5)); // provisional under MinMatches=5
        Assert.Equal(4, soloVisible.Select(r => r.Name).Distinct().Count());
        Assert.All(homes, h => Assert.Empty(h.Board.Board(LeaderboardBoards.ClassSolo).Rows));

        // -------- match 2: winners continue as a Taipei-homed tag team; LA cab still claims on LA --------
        var winners = cabs1.Where(c => c.Team == 0).ToList();
        var losers = cabs1.Where(c => c.Team == 1).ToList();
        Assert.Equal(2, winners.Count);
        // Prefer a remapped seat: an LA winner listed under Taipei. If both winners are on the same
        // server, still remap one LA (or first) cab under Taipei to replay the live 400.
        var sayla = winners.FirstOrDefault(c => c.H == taipei);
        var partner = winners.FirstOrDefault(c => c.H != taipei);
        if (sayla.H is null)
        {
            sayla = winners[0];
            partner = winners[1];
        }
        if (partner.H is null) partner = winners.First(c => c.Am != sayla.Am);

        var room2 = 0x80000000u | ((uint)laS.Block << 19) | 77u;
        var rec = new JsonObject
        {
            ["type"] = "exvs2.match-record", ["v"] = 1, ["matchId"] = $"{laS.Key.ServerId}/{room2}/offer{room2}",
            ["host"] = laS.Key.ServerId, ["roomId"] = room2, ["world"] = ClassTeam, ["mode"] = "2on2",
            ["committedAt"] = Utc().ToUnixTimeSeconds(),
            ["sides"] = new JsonArray(
                new JsonObject
                {
                    ["team"] = 0,
                    ["gids"] = new JsonArray($"{taipeiS.Key.ServerId}/{sayla.Am}", $"{taipeiS.Key.ServerId}/{partner.Am}"),
                },
                new JsonObject
                {
                    ["team"] = 1,
                    ["gids"] = new JsonArray($"{losers[0].H.S.Key.ServerId}/{losers[0].Am}", $"{losers[1].H.S.Key.ServerId}/{losers[1].Am}"),
                }),
        };
        foreach (var h in homes) { h.W.OnRecord(rec.DeepClone().AsObject()); h.W.Pump(); }

        // The cab's Client still posts to its real home (and names the wrong board, as in the live match).
        partner.H.S.Node.ResultSaved(partner.Am, room2, true, "h2", Row(partner.H, partner.Am, LeaderboardBoards.ClassSolo));
        sayla.H.S.Node.ResultSaved(sayla.Am, room2, true, "h2", Row(sayla.H, sayla.Am, LeaderboardBoards.ClassSolo));
        foreach (var c in losers)
            c.H.S.Node.ResultSaved(c.Am, room2, false, "h2", Row(c.H, c.Am, LeaderboardBoards.ClassSolo));
        await world.Pump(5);
        foreach (var h in homes) h.W.Pump();

        Assert.True(la.W.CheckClaim(room2, $"{laS.Key.ServerId}/{partner.Am}", asHost: true) is null);
        Assert.Equal(0, homes.Sum(h => h.W.ClaimsNotInRecord));
        Assert.Equal(1, homes.Sum(h => h.W.VerifiedCount) - 1); // one new verified on top of match 1
        Assert.Equal(0, homes.Sum(h => h.W.DisputedCount));
        Assert.Equal(8, homes.Sum(h => h.L.PublishedCount)); // 4 + 4, once per player per match
        Assert.True(la.L.BoardsFromWorld > 0 || partner.H.L.BoardsFromWorld > 0 || homes.Sum(h => h.L.BoardsFromWorld) > 0,
            "the match world (class-team) should override the Client-supplied class-solo board");

        foreach (var h in homes)
        {
            var cards = cabs1.Where(c => c.H == h).Select(c =>
            {
                var won1 = c.Team == 0;
                var won2 = c.Am == sayla.Am || c.Am == partner.Am;
                return (c.Am, won1 ? 1u : 0u, won1 ? 0u : 1u, won2 ? 1u : 0u, won2 ? 0u : 1u);
            }).ToArray();
            if (cards.Length > 0) Snap(h, cards);
        }
        var teamVisible = homes.SelectMany(h => Visible(h, LeaderboardBoards.ClassTeam)).ToList();
        Assert.Equal(4, teamVisible.Count);
        Assert.Equal(4, teamVisible.Select(r => r.Name).Distinct().Count());
        Assert.All(teamVisible, r => Assert.Equal(1u, r.Matches));
        Assert.All(homes, h => Assert.Empty(h.Board.Board(LeaderboardBoards.ClassTeam).Rows));
        Assert.All(homes, h => Assert.Empty(h.Board.Board(LeaderboardBoards.ClassSolo).Rows));
        // still one class-solo entry per player (match 1), not duplicated by match 2
        Assert.Equal(4, homes.SelectMany(h => Visible(h, LeaderboardBoards.ClassSolo)).Select(r => r.Name).Distinct().Count());
        Assert.All(homes, h => Assert.True(h.W.Log.Verify().Ok));
    }
}
