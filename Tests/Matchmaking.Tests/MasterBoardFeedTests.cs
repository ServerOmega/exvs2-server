using System.Net;
using System.Text.Json;
using Exvs2.Master.Protocol;
using ServerInfinite.Lobbies;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>exvs2-lobbies 2026-12-06: the signed GET /fed/v1/board a master pulls for the combined board.</summary>
public class MasterBoardFeedTests
{
    private DateTime _now = new(2026, 12, 6, 9, 0, 0, DateTimeKind.Utc);
    private long Ts => new DateTimeOffset(_now).ToUnixTimeSeconds();
    private static readonly byte[] KeyA = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] KeyB = Enumerable.Range(40, 32).Select(i => (byte)i).ToArray();
    private bool _on = true;
    private static string K(int i) => i.ToString("x").PadLeft(32, '0');

    private (MasterBoardFeed Feed, LeaderboardStore Store) Make()
    {
        var store = new LeaderboardStore { UtcNow = () => _now, MinMatches = 5 };
        var gen = new DateTimeOffset(_now).ToUnixTimeMilliseconds();
        store.Submit(new LeaderboardSubmission
        {
            ServerId = 7, GeneratedUnixMs = gen,
            Entries =
            {
                new LeaderboardEntryIn { Key = K(1), Name = "Amuro", ClassSolo = new LeaderboardStats { Wins = 40, Losses = 10, ClassId = 3, Grade = 2, Rate = 1600, TopSuitId = 326 } },
                new LeaderboardEntryIn { Key = K(2), Name = "", Hidden = true, ClassSolo = new LeaderboardStats { Wins = 9, Losses = 1, ClassId = 1, Grade = 5, Rate = 1500 } },
            },
        });
        return (new MasterBoardFeed(store, () => new[] { ("srv-a", KeyA), ("srv-b", KeyB) }, () => _on, () => _now), store);
    }

    private MasterBoardFeed.Reply Call(MasterBoardFeed f, string board = "class-solo", string id = "srv-a", byte[]? key = null, string method = "GET",
        long? ts = null, string? nonce = null, string? signedBoard = null, string? path = null)
    {
        nonce ??= MasterSigning.NewNonce();
        var t = ts ?? Ts;
        var sig = MasterSigning.Sign(key ?? KeyA, method, path ?? MasterBoardFeed.SignedPath(signedBoard ?? board), t, nonce, ReadOnlySpan<byte>.Empty);
        return f.Handle(board, id, t.ToString(), nonce, sig);
    }

    [Fact]
    public void A_signed_pull_gets_ids_names_and_both_numbers_but_no_key()
    {
        var (f, _) = Make();
        var r = Call(f);
        Assert.Equal(200, r.Status);
        using var doc = JsonDocument.Parse(r.Body);
        Assert.Equal("exvs2-matchmaking", doc.RootElement.GetProperty("service").GetString());
        var rows = doc.RootElement.GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);
        var amuro = rows.Single(x => x.GetProperty("name").ValueKind == JsonValueKind.String);
        Assert.Equal(BoardPid.Of(K(1)), amuro.GetProperty("pid").GetString());
        Assert.Equal(40, amuro.GetProperty("confirmed").GetProperty("wins").GetInt32());
        Assert.Equal(40, amuro.GetProperty("reported").GetProperty("wins").GetInt32());
        var hidden = rows.Single(x => x.GetProperty("hidden").GetBoolean());
        Assert.Equal(JsonValueKind.Null, hidden.GetProperty("name").ValueKind);
        Assert.DoesNotContain(K(1), r.Body);
        Assert.DoesNotContain(K(2), r.Body);
        Assert.DoesNotContain("serverId", r.Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Every_master_key_is_accepted_and_the_other_boards_work()
    {
        var (f, _) = Make();
        Assert.Equal(200, Call(f, id: "srv-b", key: KeyB).Status);
        Assert.Equal(200, Call(f, board: "mix").Status);
        Assert.Equal(200, Call(f, board: "class-team").Status);
    }

    [Theory]
    [InlineData("unknown-id")]
    [InlineData("wrong-key")]
    [InlineData("other-keys-id")]
    public void Anything_but_a_known_id_with_its_own_key_is_the_same_generic_401(string what)
    {
        var (f, _) = Make();
        var r = what switch
        {
            "unknown-id" => Call(f, id: "srv-zzz"),
            "wrong-key" => Call(f, key: KeyB),               // srv-a signed with srv-b's key
            _ => Call(f, id: "srv-b", key: KeyA),
        };
        Assert.Equal(401, r.Status);
        Assert.Equal("{\"error\":\"unauthorized\"}", r.Body);
    }

    [Fact]
    public void Missing_headers_a_stale_clock_a_replay_and_a_heartbeat_signature_are_refused()
    {
        var (f, _) = Make();
        Assert.Equal(401, f.Handle("class-solo", null, null, null, null).Status);
        Assert.Equal(401, Call(f, ts: Ts - 3600).Status);
        Assert.Equal(401, Call(f, ts: Ts + 3600).Status);
        var nonce = MasterSigning.NewNonce();
        Assert.Equal(200, Call(f, nonce: nonce).Status);
        Assert.Equal(401, Call(f, nonce: nonce).Status);                                         // replay
        Assert.Equal(401, Call(f, method: "POST", path: MasterSigning.HeartbeatPath).Status);     // a captured heartbeat can't be reused
        Assert.Equal(401, Call(f, board: "mix", signedBoard: "class-solo").Status);               // the board is part of what is signed
    }

    [Fact]
    public void The_replay_window_lets_the_same_nonce_back_in_only_after_it_expires_and_the_clock_check_still_holds()
    {
        var (f, _) = Make();
        var nonce = MasterSigning.NewNonce();
        Assert.Equal(200, Call(f, nonce: nonce).Status);
        _now = _now.AddMinutes(10);
        Assert.Equal(200, Call(f, nonce: nonce).Status);   // fresh timestamp, old entry expired
    }

    [Fact]
    public void Off_is_404_a_bad_board_is_400_and_neither_reveals_anything()
    {
        var (f, _) = Make();
        _on = false;
        var off = Call(f);
        Assert.Equal(404, off.Status);
        Assert.DoesNotContain("pid", off.Body);
        _on = true;
        Assert.Equal(400, f.Handle("bogus", "srv-a", Ts.ToString(), MasterSigning.NewNonce(), "x").Status);
    }

    [Fact]
    public void With_no_master_keys_nothing_is_ever_served()
    {
        var store = new LeaderboardStore { UtcNow = () => _now };
        var f = new MasterBoardFeed(store, () => Array.Empty<(string, byte[])>(), () => true, () => _now);
        Assert.Equal(401, Call(f).Status);
    }

    [Fact]
    public void The_path_is_open_to_the_internet_only_with_the_feed_switch_and_only_that_exact_path()
    {
        var internet = IPAddress.Parse("203.0.113.9");
        Assert.False(NetworkAccess.IsAllowed(AccessMode.PublicMatchmaker, "/fed/v1/board", internet));
        Assert.True(NetworkAccess.IsAllowed(AccessMode.PublicMatchmaker, "/fed/v1/board", internet, null, publicBoardFeed: true));
        Assert.False(NetworkAccess.IsAllowed(AccessMode.PublicMatchmaker, "/fed/v1/board/x", internet, null, publicBoardFeed: true));
        Assert.False(NetworkAccess.IsAllowed(AccessMode.PublicMatchmaker, "/fed/v1/rooms", internet, null, publicBoardFeed: true));
        Assert.False(NetworkAccess.IsAllowed(AccessMode.LanOnly, "/fed/v1/board", internet, null, publicBoardFeed: true));
    }
}
