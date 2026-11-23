using System.Text.Json;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [2026-11-20 status] /status counts follow the real state: a cancelled / timed-out search stops counting at once, a
// card whose presence lapsed stops counting, a reported online result ends "in match", and /status carries the region.
// All data is fake (documentation IP ranges, SIM pilot ids).
public class StatusLiveCountsTests
{
    private uint _node = 700;

    private Request.EntryMatching Entry(uint world = 23, uint? node = null, double timeout = 150)
    {
        var me = node ?? ++_node;
        var c = new Client
        {
            NodeId = me, PcbSerial = $"P{me}", LocId = $"L{me}", PrefCode = 13, GlobalIpaddress = "203.0.113.9",
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = c, MatchingTimeout = (uint)timeout,
            Myplayer = new Player { BanapassportAmId = me },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        return e;
    }

    private static Matchmaker New() => new(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1) { StaleAfter = 1e6 };

    [Fact]
    public void A_cancelled_search_stops_counting_at_once()
    {
        var mm = New();
        var a = Entry(); var b = Entry();
        mm.Entry(a, 0); mm.Entry(b, 0);
        Assert.Equal(2, mm.GetStatusCounts(1).Online);
        mm.Cancel(a.Myclient.NodeId, 2);
        var c = mm.GetStatusCounts(3);
        Assert.Equal(1, c.Online);
        Assert.Equal(1, c.Searching);
    }

    [Fact]
    public void A_timed_out_search_stops_counting()
    {
        var mm = New();
        var a = Entry(timeout: 10);
        mm.Entry(a, 0);
        mm.Check(a.Myclient.NodeId, 11);   // past its own timeout: MATCH_CANCELED
        Assert.Equal(0, mm.GetStatusCounts(12).Online);
    }

    [Fact]
    public void A_card_that_went_out_stops_counting_even_in_a_match()
    {
        var mm = New();
        var es = Enumerable.Range(0, 4).Select(_ => Entry()).ToList();
        es.ForEach(e => mm.Entry(e, 0));
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 1).Room);
        Assert.Equal(4, mm.GetStatusCounts(2).InMatch);
        var gone = new HashSet<uint> { es[0].Myplayer.BanapassportAmId, es[1].Myplayer.BanapassportAmId };
        mm.CardIn = (pilot, _) => gone.Contains(pilot) ? false : null;
        var c = mm.GetStatusCounts(30);
        Assert.Equal(2, c.InMatch);
        Assert.Equal(2, c.Online);
        Assert.Equal(1, c.Matches);
        Assert.Equal(2, mm.GetLiveCabinets(30).Count);
    }

    [Fact]
    public void A_reported_result_ends_in_match_but_keeps_the_cab_online()
    {
        var mm = New();
        var es = Enumerable.Range(0, 4).Select(_ => Entry()).ToList();
        es.ForEach(e => mm.Entry(e, 0));
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 1).Room);
        var ended = new Dictionary<uint, double>();
        mm.MatchEndedAt = p => ended.TryGetValue(p, out var t) ? t : null;
        foreach (var e in es) ended[e.Myplayer.BanapassportAmId] = 200;
        var c = mm.GetStatusCounts(201);
        Assert.Equal(0, c.InMatch);
        Assert.Equal(0, c.Matches);
        Assert.Equal(4, c.Online);           // results / continue screen: still here
        // a result older than the match (the previous one) doesn't end it
        var mm2 = New();
        var es2 = Enumerable.Range(0, 4).Select(_ => Entry()).ToList();
        es2.ForEach(e => mm2.Entry(e, 100));
        Assert.NotNull(mm2.Check(es2[0].Myclient.NodeId, 101).Room);
        mm2.MatchEndedAt = _ => 50;
        Assert.Equal(4, mm2.GetStatusCounts(102).InMatch);
    }

    [Fact]
    public void Old_card_servers_keep_the_time_windows()
    {
        var mm = New();
        var es = Enumerable.Range(0, 4).Select(_ => Entry()).ToList();
        es.ForEach(e => mm.Entry(e, 0));
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 1).Room);
        mm.CardIn = (_, _) => null;
        mm.MatchEndedAt = _ => null;
        Assert.Equal(4, mm.GetStatusCounts(100).InMatch);
    }

    [Fact]
    public void Presence_store_card_in_true_then_false_after_ttl_and_unknown_when_never_seen()
    {
        var ps = new PlayerPresenceStore();
        Assert.Null(ps.CardIn(4242, 0, 90));
        ps.Upsert(new PresenceReport { PilotId = 4242, Name = "SIM-A", Connection = "wired", Quality = "stable" }, 0);
        Assert.True(ps.CardIn(4242, 10, 90));
        Assert.False(ps.CardIn(4242, 100, 90));
        ps.Build(default, Array.Empty<LiveCabinet>(), 100, 90, 200, "t", 5, DateTime.UtcNow);   // sweeps it
        Assert.False(ps.CardIn(4242, 101, 90));
        ps.Upsert(new PresenceReport { PilotId = 4242, Name = "SIM-A" }, 200);
        Assert.True(ps.CardIn(4242, 201, 90));
    }

    [Fact]
    public void Presence_matches_done_rising_marks_the_match_end()
    {
        var ps = new PlayerPresenceStore();
        ps.Upsert(new PresenceReport { PilotId = 77, Name = "SIM-B" }, 0);
        Assert.Null(ps.MatchEndedAt(77));
        ps.Upsert(new PresenceReport { PilotId = 77, Name = "SIM-B", MatchesDone = 0 }, 5);
        Assert.Null(ps.MatchEndedAt(77));
        ps.Upsert(new PresenceReport { PilotId = 77, Name = "SIM-B", MatchesDone = 1 }, 10);
        Assert.Equal(10, ps.MatchEndedAt(77));
        ps.Upsert(new PresenceReport { PilotId = 77, Name = "SIM-B", MatchesDone = 1 }, 20);   // same count: no new end
        Assert.Equal(10, ps.MatchEndedAt(77));
        ps.Upsert(new PresenceReport { PilotId = 77, Name = "SIM-B", MatchesDone = 2 }, 30);
        Assert.Equal(30, ps.MatchEndedAt(77));
    }

    [Fact]
    public void Status_carries_the_region_when_set_and_omits_it_when_not()
    {
        var mm = New();
        var region = "na";
        var st = new MatchmakerStatus(mm, () => 1, 600, 480, version: "t", cacheSeconds: 0) { RegionCode = () => region };
        using (var d = JsonDocument.Parse(JsonSerializer.Serialize(st.Get())))
            Assert.Equal("NA", d.RootElement.GetProperty("region").GetString());
        region = "none";   // a server can never be None: left out
        using (var d = JsonDocument.Parse(JsonSerializer.Serialize(st.Get())))
            Assert.False(d.RootElement.TryGetProperty("region", out _));
        region = "";
        using (var d = JsonDocument.Parse(JsonSerializer.Serialize(st.Get())))
            Assert.False(d.RootElement.TryGetProperty("region", out _));
    }

    [Fact]
    public void A_presence_leave_drops_the_player_and_the_online_count_at_once()
    {
        var mm = New();
        var presence = new PlayerPresenceStore();
        mm.CardIn = (pilot, now) => presence.CardIn(pilot, now, 90);
        var es = Enumerable.Range(0, 4).Select(_ => Entry()).ToList();
        es.ForEach(e => mm.Entry(e, 0));
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 1).Room);
        for (var i = 0; i < es.Count; i++)
            presence.Upsert(new PresenceReport { PilotId = es[i].Myplayer.BanapassportAmId, Name = $"SIM-{i}" }, 2);
        Assert.Equal(4, mm.GetStatusCounts(3).InMatch);
        Assert.Equal(4, mm.GetStatusCounts(3).Online);
        Assert.Equal(4, presence.Build(mm.GetStatusCounts(3), mm.GetLiveCabinets(3), 3, 90, 200, "t", 5, DateTime.UtcNow).Players.Count);

        // two cabs crash / close: leave does not wait for the 90 s TTL
        presence.Leave(es[0].Myplayer.BanapassportAmId, 4);
        presence.Leave(es[1].Myplayer.BanapassportAmId, 4);
        Assert.False(presence.CardIn(es[0].Myplayer.BanapassportAmId, 4, 90));
        var c = mm.GetStatusCounts(5);
        Assert.Equal(2, c.InMatch);
        Assert.Equal(2, c.Online);
        Assert.Equal(1, c.Matches);
        var names = presence.Build(c, mm.GetLiveCabinets(5), 5, 90, 200, "t", 5, DateTime.UtcNow).Players.Select(p => p.Name).ToList();
        Assert.Equal(2, names.Count);
        Assert.DoesNotContain("SIM-0", names);
        Assert.DoesNotContain("SIM-1", names);
    }

    [Fact]
    public void One_reported_result_clears_every_in_match_seat_in_that_room()
    {
        // [2026-11-23 result-fixes] a remapped tag-team partner never talks to the team-home server; one teammate's
        // result must clear the leftover nameless in-match seat too
        var mm = New();
        var es = Enumerable.Range(0, 4).Select(_ => Entry()).ToList();
        es.ForEach(e => mm.Entry(e, 0));
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 1).Room);
        Assert.Equal(4, mm.GetStatusCounts(2).InMatch);
        mm.MatchEndedAt = p => p == es[0].Myplayer.BanapassportAmId ? 50 : null;
        var c = mm.GetStatusCounts(51);
        Assert.Equal(0, c.InMatch);
        Assert.Equal(0, c.Matches);
        Assert.Equal(4, c.Online);
    }

}
