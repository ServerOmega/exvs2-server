using System.Text.Json;
using Exvs2.Master.Boards;
using Xunit;
using static Exvs2.Master.Boards.CombinedBoard;

namespace MasterServer.Tests;

/// <summary>exvs2-lobbies 2026-12-06: the combined board merges one player's rows from every server into one row.</summary>
public class CombinedBoardTests
{
    static string Pid(int i) => "p1-" + i.ToString("x").PadLeft(24, '0');
    static Stats S(uint w, uint l, uint cls = 0, uint grade = 0, float rate = 0, uint suit = 0) => new(w, l, cls, grade, rate, suit);
    static FeedRow R(int pid, string? name, Stats conf, Stats? rep = null, bool hidden = false, bool noSnap = false) => new(Pid(pid), name, hidden, conf, rep, noSnap);
    static ServerFeed F(string server, params FeedRow[] rows) => new(server, rows);
    static Page Solo(params ServerFeed[] f) => Merge("class-solo", f);

    [Fact]
    public void A_player_on_two_servers_is_one_row_with_the_matches_added()
    {
        var p = Solo(F("la", R(1, "Amuro", S(30, 5, 3, 2, 1600), S(30, 5, 3, 2, 1600))), F("tw", R(1, "Amuro", S(15, 5, 3, 2, 1590), S(45, 10, 3, 2, 1600))));
        var row = Assert.Single(p.Rows);
        Assert.Equal("Amuro", row.Name);
        Assert.Equal(45u, row.Wins);
        Assert.Equal(10u, row.Losses);
        Assert.Equal(55u, row.Matches);
        Assert.Equal(1, row.Rank);
        Assert.Equal(1, p.Ranked);
    }

    [Fact]
    public void A_shared_baseline_or_a_raw_snapshot_is_never_counted_twice()
    {
        // both servers show the same lifetime numbers (raw snapshot / same baseline): the sum would be 80, the card says 40
        var p = Solo(F("la", R(1, "Kamille", S(40, 10, 2, 5, 1500), S(40, 10, 2, 5, 1500))), F("tw", R(1, "Kamille", S(40, 10, 2, 5, 1500), S(40, 10, 2, 5, 1500))));
        var row = Assert.Single(p.Rows);
        Assert.Equal(40u, row.Wins); Assert.Equal(10u, row.Losses);
        // one server confirmed only part of it, the other shows everything
        var q = Solo(F("la", R(1, "Kamille", S(10, 2), S(60, 20))), F("tw", R(1, "Kamille", S(60, 20), S(60, 20))));
        Assert.Equal(60u, q.Rows[0].Wins); Assert.Equal(20u, q.Rows[0].Losses);
    }

    [Fact]
    public void A_feed_without_the_lifetime_total_falls_back_to_the_best_single_row()
    {
        var p = Solo(F("old1", R(1, "Heero", S(30, 10))), F("old2", R(1, "Heero", S(20, 10))));
        Assert.Equal(30u, p.Rows[0].Wins); Assert.Equal(10u, p.Rows[0].Losses);
    }

    [Fact]
    public void Switching_servers_never_changes_a_total_or_makes_a_second_row()
    {
        var before = Solo(F("la", R(1, "Judau", S(30, 10, 3, 4, 1550), S(30, 10, 3, 4, 1550))));
        // the player moves to another server: the new row starts empty (reported total only) and nothing else changes
        var after = Solo(F("la", R(1, "Judau", S(30, 10, 3, 4, 1550), S(30, 10, 3, 4, 1550))), F("tw", R(1, "Judau", S(0, 0), S(30, 10, 3, 4, 1550))));
        Assert.Equal(before.Rows[0], after.Rows[0]);
        Assert.Single(after.Rows);
        // and keeps growing from there
        var later = Solo(F("la", R(1, "Judau", S(30, 10, 3, 4, 1550), S(30, 10, 3, 4, 1550))), F("tw", R(1, "Judau", S(5, 2, 3, 4, 1560), S(35, 12, 3, 4, 1560))));
        Assert.Equal(35u, later.Rows[0].Wins); Assert.Equal(12u, later.Rows[0].Losses);
    }

    [Fact]
    public void Class_and_rate_come_from_one_row_the_most_advanced_one()
    {
        var p = Solo(F("la", R(1, "Banagher", S(20, 10, 2, 7, 1400, 11), S(50, 20, 4, 1, 1900))), F("tw", R(1, "Banagher", S(30, 10, 4, 1, 1900, 22), S(50, 20, 4, 1, 1900))));
        var row = p.Rows[0];
        Assert.Equal(4u, row.ClassId); Assert.Equal(1u, row.Grade); Assert.Equal(1900f, row.Rate);
        Assert.Equal(22u, row.TopSuitId);   // the row with the most matches that names a suit
    }

    [Fact]
    public void A_name_one_server_sent_is_shown_even_if_another_server_marked_it_hidden()
    {
        var p = Solo(F("la", R(1, "Secret", S(30, 10, 1, 1, 1500), S(30, 10, 1, 1, 1500))), F("tw", R(1, null, S(10, 5, 1, 1, 1500), S(40, 15, 1, 1, 1500), hidden: true)));
        var row = Assert.Single(p.Rows);
        // [2026-12-13 show names]
        Assert.False(row.Hidden);
        Assert.Equal("Secret", row.Name);
    }

    [Fact]
    public void Different_players_with_the_same_name_stay_two_rows()
    {
        var p = Solo(F("la", R(1, "Amuro", S(30, 10, 1, 1, 1500)), R(2, "Amuro", S(20, 10, 1, 1, 1400))));
        Assert.Equal(2, p.Rows.Count);
        Assert.All(p.Rows, r => Assert.Equal("Amuro", r.Name));
    }

    [Fact]
    public void The_minimum_applies_to_the_merged_total()
    {
        var p = Solo(F("la", R(1, "Setsuna", S(2, 1, 1, 5, 1500), S(2, 1, 1, 5, 1500))), F("tw", R(1, "Setsuna", S(2, 1, 1, 5, 1500), S(4, 2, 1, 5, 1500))));
        // 3 + 3 = 6 on the merged total, but the card reports only 4 + 2 = 6: ranked at the minimum of 5
        Assert.Equal(6u, p.Rows[0].Matches);
        Assert.Empty(p.Provisional);
        var q = Solo(F("la", R(2, "Newbie", S(2, 1, 1, 5, 1500), S(2, 1, 1, 5, 1500))));
        Assert.Empty(q.Rows);
        Assert.Equal(1, q.ProvisionalCount);
    }

    [Fact]
    public void Ranking_matches_a_single_board_class_then_rate_and_mix_by_Wilson()
    {
        var c = Solo(F("la", R(1, "LowClass", S(90, 1, 1, 1, 1999)), R(2, "Ace", S(5, 5, 3, 5, 1400)), R(3, "Ace2", S(3, 7, 3, 5, 1600))));
        Assert.Equal(new[] { "Ace2", "Ace", "LowClass" }, c.Rows.Select(r => r.Name));
        var m = Merge("mix", new[] { F("la", R(1, "NINE-ONE", S(9, 1)), R(2, "BIG", S(45, 5)), R(3, "FIVE-ZERO", S(5, 0))) });
        Assert.Equal(new[] { "BIG", "NINE-ONE", "FIVE-ZERO" }, m.Rows.Select(r => r.Name));
        Assert.All(m.Rows, r => Assert.Equal(0u, r.ClassId));
    }

    [Fact]
    public void Bad_input_is_dropped_or_clamped_and_a_server_cannot_list_a_player_twice()
    {
        var p = Solo(F("liar",
            R(1, "Dup", S(10, 0, 1, 1, 1500)), R(1, "Dup", S(10, 0, 1, 1, 1500)),
            new FeedRow("not-an-id", "Bad", false, S(99, 0), null),
            new FeedRow("p1-" + new string('G', 24), "Bad2", false, S(99, 0), null),
            R(2, new string('X', 200) + "\u0007", S(4_000_000_000, 4_000_000_000, 99, 99, float.PositiveInfinity, 4_000_000_000))));
        Assert.Equal(2, p.Rows.Count);
        var dup = p.Rows.Single(r => r.Name == "Dup");
        Assert.Equal(10u, dup.Wins);
        var big = p.Rows.Single(r => r.Name!.StartsWith("XXX"));
        Assert.Equal(MaxNameChars, big.Name!.Length);
        Assert.Equal(MaxCount, big.Wins); Assert.Equal(0u, big.ClassId); Assert.Equal(0f, big.Rate); Assert.Equal(0u, big.TopSuitId);
    }

    [Fact]
    public void The_published_page_carries_no_id_of_any_kind()
    {
        var p = Solo(F("la", R(7, "Amuro", S(30, 10, 1, 1, 1500), S(30, 10, 1, 1, 1500))), F("tw", R(7, "Amuro", S(5, 5, 1, 1, 1500), S(35, 15, 1, 1, 1500))));
        var json = JsonSerializer.Serialize(p);
        Assert.DoesNotContain("p1-", json);
        Assert.DoesNotContain("pid", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("server", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("key", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Server_order_does_not_change_the_result()
    {
        var a = F("la", R(1, "Amuro", S(30, 10, 3, 2, 1600, 5), S(30, 10, 3, 2, 1600)), R(2, "Kamille", S(10, 10, 2, 3, 1500)));
        var b = F("tw", R(1, "Amuro", S(20, 5, 3, 2, 1590, 6), S(50, 15, 3, 2, 1600)), R(3, "Heero", S(9, 1, 1, 1, 1450)));
        Assert.Equal(Solo(a, b).Rows, Solo(b, a).Rows);
    }

    // ---- 2026-12-08: the card's snapshot (name, class, total) sits on one server, its confirmed matches on the others ----

    [Fact]
    public void Matches_confirmed_on_servers_that_hold_no_snapshot_join_the_row_of_the_server_that_holds_it()
    {
        // what the three servers sent for one pilot on 2026-12-08: the home server has the snapshot and no confirmed match,
        // the other two have confirmed matches and no snapshot (no name, no class)
        var home = F("la", R(1, "BIG", S(0, 0, 0, 0, 0, 7), S(39, 88, 2, 4, 1650, 7)));
        var paris = F("par", R(1, null, S(12, 18), null, noSnap: true));
        var taipei = F("tw", R(1, null, S(17, 22), null, noSnap: true));
        var p = Solo(home, paris, taipei);
        var row = Assert.Single(p.Rows);
        Assert.Equal("BIG", row.Name);
        Assert.Equal((29u, 40u, 69u), (row.Wins, row.Losses, row.Matches));
        Assert.Equal((2u, 4u, 1650f), (row.ClassId, row.Grade, row.Rate));   // the home server's class, within what 69 matches allow
        Assert.Equal(7u, row.TopSuitId);
        Assert.Equal(1, p.Ranked);
        // and it doesn't depend on who answered first
        Assert.Equal(p.Rows, Solo(taipei, paris, home).Rows);
    }

    [Fact]
    public void With_no_server_holding_the_snapshot_the_confirmed_matches_just_add_up()
    {
        var p = Solo(F("par", R(1, null, S(12, 18), null, noSnap: true)), F("tw", R(1, null, S(17, 22), null, noSnap: true)));
        var row = Assert.Single(p.Rows);
        Assert.Equal((29u, 40u), (row.Wins, row.Losses));
        Assert.True(row.Hidden);   // nobody knows the name, so the page shows it the way it shows a hidden one
        Assert.Null(row.Name);
        Assert.Equal(0u, row.ClassId);
    }

    [Fact]
    public void The_total_is_still_capped_by_the_card_total_when_the_home_server_has_one()
    {
        var p = Solo(F("la", R(1, "Kira", S(0, 0), S(10, 10, 1, 5, 1500))), F("par", R(1, null, S(30, 0), null, noSnap: true)));
        Assert.Equal((10u, 0u), (p.Rows[0].Wins, p.Rows[0].Losses));   // 30 confirmed elsewhere, the card says 10
    }

    [Fact]
    public void A_reported_class_is_cut_back_to_what_the_confirmed_matches_allow()
    {
        // a card that reports Extreme 1 at rate 2500 with one confirmed match in total: one match moves it five grades, 100 rate
        var p = Merge("class-solo", new[] { F("la", R(1, "Cheat", S(0, 0), S(1, 0, 4, 1, 2500))), F("tw", R(1, null, S(1, 0), null, noSnap: true)) }, minMatches: 1);
        var row = Assert.Single(p.Rows);
        Assert.Equal((1u, 5u, 1600f), (row.ClassId, row.Grade, row.Rate));
        // with 30 matches the same report is within reach
        var q = Merge("class-solo", new[] { F("la", R(1, "Real", S(0, 0), S(30, 0, 2, 4, 1650))), F("tw", R(1, null, S(30, 0), null, noSnap: true)) }, minMatches: 1);
        Assert.Equal((2u, 4u, 1650f), (q.Rows[0].ClassId, q.Rows[0].Grade, q.Rows[0].Rate));
        Assert.Equal(1, LevelOf(1, 10));
        Assert.Equal((4u, 1u), FromLevel(LevelOf(4, 1), 1));
    }

    [Fact]
    public void A_name_hidden_on_the_home_server_stays_hidden_when_only_other_servers_confirmed_matches()
    {
        var p = Solo(F("la", R(1, null, S(0, 0), S(20, 20, 2, 4, 1600), hidden: true)), F("par", R(1, null, S(10, 10), null, noSnap: true)));
        var row = Assert.Single(p.Rows);
        Assert.True(row.Hidden);
        Assert.Null(row.Name);
        Assert.DoesNotContain("BIG", JsonSerializer.Serialize(p));
    }

    [Fact]
    public void A_card_with_no_confirmed_match_anywhere_is_not_listed_and_its_name_never_leaves()
    {
        var p = Solo(F("la", R(1, "Ghost", S(0, 0), S(50, 50, 3, 3, 1700))));
        Assert.Empty(p.Rows);
        Assert.Empty(p.Provisional);
        Assert.DoesNotContain("Ghost", JsonSerializer.Serialize(p));
    }

    [Fact]
    public void Mix_has_no_class_and_still_merges_the_partial_rows()
    {
        var p = Merge("mix", new[] { F("la", R(1, "Mixer", S(0, 0), S(5, 5))), F("tw", R(1, null, S(10, 10), null, noSnap: true)) });
        var row = Assert.Single(p.Rows);
        Assert.Equal("Mixer", row.Name);
        Assert.Equal((0u, 0u, 0f), (row.ClassId, row.Grade, row.Rate));
        Assert.Equal((5u, 5u), (row.Wins, row.Losses));   // capped by the card total
    }

    // ---- 2026-12-08 board names: a name-only row (the card's snapshot on a server has no numbers on this board) ----

    [Fact]
    public void A_name_only_row_from_the_home_server_names_matches_confirmed_elsewhere()
    {
        // Mix: the home server holds the card's snapshot (class numbers only, so no Mix total) and confirmed nothing on Mix;
        // another server confirmed the Mix matches and holds no snapshot
        var home = F("la", R(1, "Tummy", S(0, 0), null, noSnap: true));
        var taipei = F("tw", R(1, null, S(10, 10), null, noSnap: true));
        var p = Merge("mix", new[] { home, taipei });
        var row = Assert.Single(p.Rows);
        Assert.Equal("Tummy", row.Name);
        Assert.False(row.Hidden);
        Assert.Equal((10u, 10u, 20u), (row.Wins, row.Losses, row.Matches));   // the name-only row doesn't cap the sum at 0
        Assert.Equal(p.Rows, Merge("mix", new[] { taipei, home }).Rows);
    }

    [Fact]
    public void A_name_only_row_does_not_lift_or_lower_the_cap_from_a_real_snapshot()
    {
        var p = Merge("mix", new[]
        {
            F("la", R(1, "Cap", S(0, 0), null, noSnap: true)),
            F("par", R(1, "Cap", S(0, 0), S(6, 6))),
            F("tw", R(1, null, S(9, 9), null, noSnap: true)),
        });
        Assert.Equal((6u, 6u), (p.Rows[0].Wins, p.Rows[0].Losses));
    }

    [Fact]
    public void A_hidden_name_only_row_keeps_the_card_hidden()
    {
        var p = Merge("mix", new[] { F("la", R(1, null, S(0, 0), null, hidden: true, noSnap: true)), F("tw", R(1, null, S(5, 5), null, noSnap: true)) });
        var row = Assert.Single(p.Rows);
        Assert.True(row.Hidden);
        Assert.Null(row.Name);
    }

    [Fact]
    public void A_name_only_row_with_no_confirmed_match_anywhere_is_not_listed()
    {
        var p = Merge("mix", new[] { F("la", R(1, "Lonely", S(0, 0), null, noSnap: true)) });
        Assert.Empty(p.Rows);
        Assert.Empty(p.Provisional);
        Assert.DoesNotContain("Lonely", JsonSerializer.Serialize(p));
    }
}
