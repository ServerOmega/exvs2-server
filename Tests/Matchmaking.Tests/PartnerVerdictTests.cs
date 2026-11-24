using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-11-23 partner verdict] Teams come from the game's mutually reported partners when every cab says.</summary>
public sealed class PartnerVerdictTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "partner-verdict-" + Guid.NewGuid().ToString("n"));
    private readonly FedKey _key = FedKey.Create();
    private readonly DateTimeOffset _t0 = DateTimeOffset.UtcNow;
    private const uint S = 2_133_680_843, K = 2_078_118_117, Sa = 2_146_917_135, A = 2_131_559_272;
    private const string Peer = "srv1-peerpeerpeerpeerpe";
    private uint _room = 1;

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private FedResultWatch Watch(ConfirmedLeaderboard? ledger = null)
    {
        var cfg = new FedMatchLogConfigurations { Enabled = true, ClaimWindowHours = 1 };
        return new FedResultWatch(new FedMatchLog(Path.Combine(_root, "log-" + Guid.NewGuid().ToString("n")[..6]), _key, cfg, () => _t0), _key, cfg, () => _t0)
        {
            HostOfRoom = r => Matchmaker.IsFedRoomId(r) ? _key.ServerId : null, WatchLocalRooms = true, Ledger = ledger,
        };
    }

    private JsonObject Record(uint room, uint[] t0, uint[] t1, string home = "") => new()
    {
        ["type"] = "exvs2.match-record", ["v"] = 1, ["matchId"] = $"{_key.ServerId}/Lboot/{room}", ["host"] = _key.ServerId,
        ["scope"] = "local", ["roomId"] = room, ["world"] = 13, ["mode"] = "class-solo", ["committedAt"] = _t0.ToUnixTimeSeconds(),
        ["sides"] = new JsonArray(new[] { t0, t1 }.Select((t, i) => (JsonNode)new JsonObject
        {
            ["team"] = i, ["gids"] = new JsonArray(t.Select(p => (JsonNode)JsonValue.Create($"{(home.Length > 0 && p == Sa ? home : _key.ServerId)}/{p}")!).ToArray()),
        }).ToArray()),
    };

    private (long V, long D, string[] Reasons) Play(uint[] record0, uint[] record1, (uint Pilot, string Outcome, uint? Partner)[] claims)
    {
        var w = Watch();
        var room = _room++;
        w.OnRecord(Record(room, record0, record1));
        foreach (var c in claims) w.OnLocalResult(c.Pilot, room, c.Outcome, "", "card-server", partner: c.Partner);
        w.Pump();
        return (w.VerifiedCount, w.DisputedCount, ((JsonObject?)w.StatusJson()["reasons"])?.Select(kv => kv.Key).ToArray() ?? Array.Empty<string>());
    }

    /// <summary>Win for the actual pair (a, b), loss for (c, d), with or without the partner field.</summary>
    private static (uint, string, uint?)[] Claims(uint a, uint b, uint c, uint d, bool partners = true) => new (uint, string, uint?)[]
    {
        (a, FedOutcome.Win, partners ? b : null), (b, FedOutcome.Win, partners ? a : null),
        (c, FedOutcome.Loss, partners ? d : null), (d, FedOutcome.Loss, partners ? c : null),
    };

    public static IEnumerable<object[]> LiveCases() => new[]
    {
        // time PT, record team 0, record team 1, actual winners, actual losers, old verdict was consistent
        new object[] { "09:57", new[] { S, Sa }, new[] { A, K }, new[] { S, Sa }, new[] { A, K }, true },
        new object[] { "11:56", new[] { A, Sa }, new[] { S, K }, new[] { S, A }, new[] { K, Sa }, false },
        new object[] { "12:00", new[] { S, Sa }, new[] { K, A }, new[] { A, S }, new[] { Sa, K }, false },
        new object[] { "12:04", new[] { A, K }, new[] { Sa, S }, new[] { S, Sa }, new[] { A, K }, true },
        new object[] { "12:14", new[] { A, S }, new[] { K, Sa }, new[] { S, Sa }, new[] { A, K }, false },
        new object[] { "12:21", new[] { S, Sa }, new[] { A, K }, new[] { S, K }, new[] { A, Sa }, false },
        new object[] { "21:04 custom", new[] { S, K }, new[] { A, Sa }, new[] { S, K }, new[] { A, Sa }, true },
        new object[] { "21:19 room 3397166863", new[] { A, Sa }, new[] { S, K }, new[] { A, S }, new[] { Sa, K }, false },
        new object[] { "21:28", new[] { S, Sa }, new[] { A, K }, new[] { S, Sa }, new[] { A, K }, true },
    };

    [Theory]
    [MemberData(nameof(LiveCases))]
    public void Todays_live_matches_are_decided_from_the_games_partners(string when, uint[] r0, uint[] r1, uint[] win, uint[] loss, bool oldConsistent)
    {
        _ = when;
        var withPartners = Play(r0, r1, Claims(win[0], win[1], loss[0], loss[1]));
        Assert.Equal((1L, 0L), (withPartners.V, withPartners.D));
        // the same claims from an older Client keep the old record-based verdict
        var legacy = Play(r0, r1, Claims(win[0], win[1], loss[0], loss[1], partners: false));
        Assert.Equal(oldConsistent ? (1L, 0L) : (0L, 1L), (legacy.V, legacy.D));
        if (!oldConsistent) Assert.Contains("team-disagrees", legacy.Reasons);
    }

    [Fact]
    public void A_one_way_partner_is_withheld()
    {
        var r = Play(new[] { A, Sa }, new[] { S, K }, new (uint, string, uint?)[]
            { (A, FedOutcome.Win, S), (S, FedOutcome.Win, K), (K, FedOutcome.Loss, Sa), (Sa, FedOutcome.Loss, K) });
        Assert.Equal((0L, 1L), (r.V, r.D));
        Assert.Contains("partner-not-mutual", r.Reasons);
    }

    [Fact]
    public void A_partner_outside_the_record_is_withheld()
    {
        var r = Play(new[] { A, Sa }, new[] { S, K }, new (uint, string, uint?)[]
            { (A, FedOutcome.Win, 99), (S, FedOutcome.Win, A), (K, FedOutcome.Loss, Sa), (Sa, FedOutcome.Loss, K) });
        Assert.Equal((0L, 1L), (r.V, r.D));
        Assert.Contains("partner-not-in-record", r.Reasons);
    }

    [Fact]
    public void Valid_pairs_still_need_opposite_results()
    {
        var r = Play(new[] { A, Sa }, new[] { S, K }, new (uint, string, uint?)[]
            { (A, FedOutcome.Win, S), (S, FedOutcome.Win, A), (K, FedOutcome.Win, Sa), (Sa, FedOutcome.Win, K) });
        Assert.Equal((0L, 1L), (r.V, r.D));
        Assert.Contains("both-win", r.Reasons);
        var split = Play(new[] { A, Sa }, new[] { S, K }, new (uint, string, uint?)[]
            { (A, FedOutcome.Win, S), (S, FedOutcome.Loss, A), (K, FedOutcome.Loss, Sa), (Sa, FedOutcome.Loss, K) });
        Assert.Contains("team-disagrees", split.Reasons);
    }

    [Fact]
    public void Mixed_versions_keep_the_record_only_when_every_supplied_partner_agrees_with_it()
    {
        // three new Clients agree with the planned teams, one old Client is silent: the record decides
        var ok = Play(new[] { S, Sa }, new[] { A, K }, new (uint, string, uint?)[]
            { (S, FedOutcome.Win, Sa), (Sa, FedOutcome.Win, S), (A, FedOutcome.Loss, K), (K, FedOutcome.Loss, null) });
        Assert.Equal((1L, 0L), (ok.V, ok.D));
        // a supplied partner contradicts the record while one cab is silent: never guessed, withheld
        var bad = Play(new[] { A, Sa }, new[] { S, K }, new (uint, string, uint?)[]
            { (A, FedOutcome.Win, S), (S, FedOutcome.Win, A), (K, FedOutcome.Loss, Sa), (Sa, FedOutcome.Loss, null) });
        Assert.Equal((0L, 1L), (bad.V, bad.D));
        Assert.Contains("partner-incomplete-record-disagrees", bad.Reasons);
    }

    [Fact]
    public void Cpu_partner_zero_makes_a_one_human_team()
    {
        var w = Watch();
        var room = _room++;
        w.OnRecord(Record(room, new[] { A }, new[] { S }));
        w.OnLocalResult(A, room, FedOutcome.Win, "", "card-server", partner: 0);
        w.OnLocalResult(S, room, FedOutcome.Loss, "", "card-server", partner: 0);
        w.Pump();
        Assert.Equal(1, w.VerifiedCount);
    }

    [Fact]
    public void A_changed_partner_for_the_same_seat_is_a_conflict_and_a_retry_is_not()
    {
        var w = Watch();
        var room = _room++;
        w.OnRecord(Record(room, new[] { A, Sa }, new[] { S, K }));
        foreach (var c in Claims(A, S, K, Sa)) w.OnLocalResult(c.Item1, room, c.Item2, "", "card-server", partner: c.Item3);
        w.OnLocalResult(A, room, FedOutcome.Win, "", "card-server", partner: S);   // the same save retried
        w.Pump();
        Assert.Equal(1, w.VerifiedCount);
        // the room is final: the same claims arriving again (Client retry after a restart) decide nothing twice
        foreach (var c in Claims(A, S, K, Sa)) w.OnLocalResult(c.Item1, room, c.Item2, "", "card-server", partner: c.Item3);
        w.Pump();
        Assert.Equal((1L, 0L), (w.VerifiedCount, w.DisputedCount));
        var w2 = Watch();
        var room2 = _room++;
        w2.OnRecord(Record(room2, new[] { A, Sa }, new[] { S, K }));
        w2.OnLocalResult(A, room2, FedOutcome.Win, "", "card-server", partner: Sa);
        w2.OnLocalResult(A, room2, FedOutcome.Win, "", "card-server", partner: S);  // a different story for the same seat
        foreach (var c in Claims(A, S, K, Sa).Skip(1)) w2.OnLocalResult(c.Item1, room2, c.Item2, "", "card-server", partner: c.Item3);
        w2.Pump();
        Assert.Equal(1, w2.DisputedCount);
        Assert.Contains("conflicting-claims", ((JsonObject)w2.StatusJson()["reasons"]!).Select(kv => kv.Key));
    }

    [Fact]
    public void A_peer_claim_carries_its_partner_through_the_signed_log()
    {
        var w = Watch();
        var room = 0x80000000u | (7u << 19) | 5;
        w.OnRecord(Record(room, new[] { A, Sa }, new[] { S, K }, home: Peer));
        w.OnLocalResult(A, room, FedOutcome.Win, "", "card-server", partner: S);
        w.OnLocalResult(S, room, FedOutcome.Win, "", "card-server", partner: A);
        w.OnLocalResult(K, room, FedOutcome.Loss, "", "card-server", partner: Sa);
        w.OnPeerClaim(new JsonObject
        {
            ["type"] = "exvs2.result-claim", ["v"] = 1, ["by"] = Peer, ["host"] = _key.ServerId, ["roomId"] = room, ["matchId"] = "",
            ["gid"] = $"{Peer}/{Sa}", ["outcome"] = FedOutcome.Loss, ["resultHash"] = "", ["at"] = _t0.ToUnixTimeSeconds(), ["partner"] = K, ["sig"] = "x",
        });
        w.Pump();
        Assert.Equal((1L, 0L), (w.VerifiedCount, w.DisputedCount));
    }
}
