using System.Text.Json;
using Exvs2.Master.Protocol;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

// [exvs2-lobbies 2026-11-21 player region] Players choose Auto (default, from public IP), None, or a manual region.
// The server's region is the reply's top-level tag ("via"), not a fallback on the player's badge.
public class PlayerRegionTests
{
    private uint _node = 5000;

    private static Client Cl(uint node)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"P{node}", LocId = $"L{node}", PrefCode = 13,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private Request.EntryMatching Entry(uint am)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(++_node), MatchingTimeout = 600,
            Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = 20 }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        return e;
    }

    private static Matchmaker New(Func<uint, PlayerConn> of) =>
        new(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, ConnFilterEnabled = true, ConnFilterWidenSteps = new double[] { 60, 120 }, ConnectionOf = of,
        };

    private static PlayerConn R(string? region, bool same = false, bool noWiden = false) =>
        new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, Region = region, SameRegion = same, NoWiden = noWiden };

    [Theory]
    [InlineData("jp", "JP")]
    [InlineData(" TWN ", "TWN")]
    [InlineData("none", RegionCodes.None)]
    [InlineData("None", RegionCodes.None)]
    [InlineData("auto", RegionCodes.Auto)]
    [InlineData("AUTO", RegionCodes.Auto)]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("Mars", "")]
    [InlineData("USA", "")]
    public void Player_choice_is_validated_against_the_fixed_list(string? input, string expected) =>
        Assert.Equal(expected, RegionCodes.CleanPlayer(input));

    [Fact]
    public void Shown_uses_detected_for_auto_and_does_not_use_the_server()
    {
        Assert.Equal("JP", RegionCodes.Shown("JP", "NA"));
        Assert.Equal("", RegionCodes.Shown("none", "NA"));
        Assert.Equal("NA", RegionCodes.Shown("", "NA"));          // Auto + detected
        Assert.Equal("NA", RegionCodes.Shown("auto", "NA"));
        Assert.Equal("NA", RegionCodes.Shown("Mars", "NA"));      // invalid = Auto
        Assert.Equal("", RegionCodes.Shown("", ""));
        Assert.Null(RegionCodes.Resolve(null, null));
        Assert.Equal("", RegionCodes.Clean(RegionCodes.None));
        Assert.Equal("", RegionCodes.Clean(RegionCodes.Auto));
        Assert.True(RegionCodes.IsAuto("") && RegionCodes.IsAuto("auto"));
    }

    private static PlayerListReply Build(PlayerPresenceStore s, IReadOnlyList<LiveCabinet>? live = null) =>
        s.Build(new Matchmaker.StatusCounts(1, 0, 0, 0), live ?? Array.Empty<LiveCabinet>(), 5, 90, 200, "t", 5, DateTime.UtcNow);

    [Fact]
    public void Players_rows_carry_the_players_own_or_detected_region_never_the_server()
    {
        var geo = new ServerInfinite.PlayerList.MapGeoRegionLookup(new Dictionary<string, string> { ["203.0.113.10"] = "NA" });
        var s = new PlayerPresenceStore { RegionCode = () => "TWN", Geo = geo };
        var ip = System.Net.IPAddress.Parse("203.0.113.10");
        s.Upsert(new PresenceReport { PilotId = 1, Name = "Own", Region = "jp" }, 1, ip);
        s.Upsert(new PresenceReport { PilotId = 2, Name = "Hid", Region = "none" }, 1, ip);
        s.Upsert(new PresenceReport { PilotId = 3, Name = "Auto" }, 1, ip);                    // old Client / Auto
        s.Upsert(new PresenceReport { PilotId = 4, Name = "Bad", Region = "Atlantis" }, 1, ip);
        s.Upsert(new PresenceReport { PilotId = 5, Name = "NoGeo", Region = "auto" }, 1);     // no IP / no detection
        var r = Build(s);
        Assert.Equal("TWN", r.Region);                                                      // reply = the server's own tag
        var by = r.Players.ToDictionary(p => p.Name!, p => p.Region);
        Assert.Equal("JP", by["Own"]);
        Assert.Equal("none", by["Hid"]);
        Assert.Equal("NA", by["Auto"]);
        Assert.Equal("NA", by["Bad"]);
        Assert.Null(by["NoGeo"]);
        Assert.Contains("\"region\":\"none\"", JsonSerializer.Serialize(r));
        Assert.DoesNotContain("203.0.113", JsonSerializer.Serialize(r));

        var live = Build(s, new[] { new LiveCabinet(1, "searching", "w", 0), new LiveCabinet(99, "searching", "w", 0) });
        Assert.Equal("JP", live.Players[0].Region);
        Assert.Null(live.Players[1].Region);   // no presence: no chip, not TWN

        s.Upsert(new PresenceReport { PilotId = 1, Name = "Own", Region = "auto" }, 2, ip);
        Assert.Equal("NA", Build(s).Players.Single(p => p.Name == "Own").Region);
    }

    [Fact]
    public void None_is_carried_even_when_the_server_has_no_region()
    {
        var s = new PlayerPresenceStore();
        s.Upsert(new PresenceReport { PilotId = 1, Name = "A", Region = "NONE" }, 1);
        s.Upsert(new PresenceReport { PilotId = 2, Name = "B" }, 1);
        var r = Build(s);
        Assert.Null(r.Region);
        Assert.Equal("none", r.Players.Single(p => p.Name == "A").Region);
        Assert.Null(r.Players.Single(p => p.Name == "B").Region);
    }

    [Fact]
    public void RegionOf_uses_the_pick_and_treats_none_as_unknown()
    {
        var s = new PlayerPresenceStore { RegionCode = () => "EU" };
        s.Upsert(new PresenceReport { PilotId = 1, Region = "KR", RegionFilter = "same" }, 0);
        s.Upsert(new PresenceReport { PilotId = 2, Region = "none", RegionFilter = "same" }, 0);
        s.Upsert(new PresenceReport { PilotId = 3 }, 0);
        Assert.Equal(("KR", true), s.RegionOf(1, 1, 90));
        Assert.Equal(((string?)null, true), s.RegionOf(2, 1, 90));
        Assert.Equal(((string?)null, false), s.RegionOf(3, 1, 90));  // Auto, no detection: counts as any, not EU
        Assert.Null(s.RegionOf(3, 500, 90));
    }

    [Fact]
    public void RegionAllowed_rules()
    {
        Assert.True(ConnectionFilter.RegionAllowed(R("NA"), R("JP")));                    // nobody asked
        Assert.False(ConnectionFilter.RegionAllowed(R("NA", true), R("JP")));
        Assert.False(ConnectionFilter.RegionAllowed(R("NA"), R("JP", true)));             // the other side's choice counts too
        Assert.True(ConnectionFilter.RegionAllowed(R("NA", true), R("NA")));
        Assert.True(ConnectionFilter.RegionAllowed(R("NA", true), R(null)));              // None / unknown = any
        Assert.True(ConnectionFilter.RegionAllowed(R(null, true), R("JP")));
    }

    [Fact]
    public void Team_region_is_common_or_unknown_and_same_region_stays_on_through_widening()
    {
        Assert.Equal("JP", ConnectionFilter.Combine(new[] { R("JP"), R("JP") }).Region);
        Assert.Null(ConnectionFilter.Combine(new[] { R("JP"), R("KR") }).Region);
        Assert.Null(ConnectionFilter.Combine(new[] { R("JP"), R(null) }).Region);
        Assert.True(ConnectionFilter.Combine(new[] { R("JP", true), R("JP") }).SameRegion);
        Assert.True(ConnectionFilter.Combine(new[] { R("JP", true) }, 1, 2).SameRegion);   // stays on after the first step
        Assert.True(ConnectionFilter.Combine(new[] { R("JP", true) }, 2, 2).SameRegion);   // and at the last step
        Assert.True(ConnectionFilter.Combine(new[] { R("JP", true, noWiden: true) }, 2, 2).SameRegion);
    }

    [Fact]
    public void Same_region_only_keeps_other_regions_apart_through_every_widening_step()
    {
        var conns = new Dictionary<uint, PlayerConn> { [1] = R("NA", true), [2] = R("JP"), [3] = R("NA"), [4] = R(null) };
        PlayerConn Of(uint am) => conns.TryGetValue(am, out var c) ? c : PlayerConn.Default;

        var mm = New(Of);
        var a = Entry(1); var b = Entry(2);
        mm.Entry(a, 0); mm.Entry(b, 0);
        Assert.Null(mm.Check(a.Myclient.NodeId, 30).Room);
        Assert.True(mm.ConnFilterBlocks > 0);
        Assert.Null(mm.Check(a.Myclient.NodeId, 61).Room);                // first widening step: still same region only
        Assert.Null(mm.Check(a.Myclient.NodeId, 121).Room);               // last widening step: still apart

        var mm2 = New(Of);
        var c = Entry(1); var d = Entry(3);
        mm2.Entry(c, 0); mm2.Entry(d, 0);
        Assert.NotNull(mm2.Check(c.Myclient.NodeId, 1).Room);               // same region at once

        var mm3 = New(Of);
        var e = Entry(1); var f = Entry(4);
        mm3.Entry(e, 0); mm3.Entry(f, 0);
        Assert.NotNull(mm3.Check(e.Myclient.NodeId, 1).Room);               // None counts as any
    }

    [Fact]
    public void Same_region_only_holds_in_the_human_first_pass_and_the_quality_fallback_without_never_widen()
    {
        var conns = new Dictionary<uint, PlayerConn> { [1] = R("NA", true), [2] = R("EU") };
        PlayerConn Of(uint am) => conns.TryGetValue(am, out var c) ? c : PlayerConn.Default;

        var mm = New(Of);
        mm.MinimizeHumanWait = true;
        mm.QualityFallback = true;
        mm.QualityFallbackSeconds = 30;
        var a = Entry(1); var b = Entry(2);
        mm.Entry(a, 0); mm.Entry(b, 0);
        Assert.Null(mm.Check(a.Myclient.NodeId, 0).Room);                 // human-first relaxed pass
        Assert.Null(mm.Check(a.Myclient.NodeId, 31).Room);                // quality fallback
        Assert.Null(mm.Check(a.Myclient.NodeId, 124).Room);               // past every widening step
        Assert.Equal(0, mm.QualityFallbackRooms);

        conns[2] = R(null);                                               // None / not set still counts as any
        var mm2 = New(Of);
        mm2.MinimizeHumanWait = true;
        var c = Entry(1); var d = Entry(2);
        mm2.Entry(c, 0); mm2.Entry(d, 0);
        Assert.NotNull(mm2.Check(c.Myclient.NodeId, 0).Room);
    }

    [Fact]
    public void Online_tag_partners_still_meet_across_regions()
    {
        var conns = new Dictionary<uint, PlayerConn> { [1] = R("NA", true), [2] = R("EU", true) };
        var mm = New(am => conns.TryGetValue(am, out var c) ? c : PlayerConn.Default);
        Request.EntryMatching Tag(uint am)
        {
            var e = Entry(am);
            e.World.WorldId = 5;
            e.Myplayer.Parameters[1].parameter = 100010;                  // same pair key
            return e;
        }
        var a = Tag(1); var b = Tag(2);
        mm.Entry(a, 0); mm.Entry(b, 0);
        Assert.NotNull(mm.Check(a.Myclient.NodeId, 1).Room);               // chose each other: region is not applied
    }

    [Fact]
    public void Service_applies_the_player_region_and_the_server_switch()
    {
        var presence = new PlayerPresenceStore { RegionCode = () => "NA" };
        var opts = new ConnectionFilterConfigurations { Enabled = true };
        var svc = new ConnectionFilterService(presence, opts, clock: () => 1);
        presence.Upsert(new PresenceReport { PilotId = 7, Region = "eu", RegionFilter = "same" }, 0);
        var c = svc.Lookup(7, 1);
        Assert.Equal("EU", c.Region);
        Assert.True(c.SameRegion);
        var st = svc.Status(7, 1);
        Assert.Equal("EU", st.Region);
        Assert.True(st.SameRegion);
        opts.RegionFilter = false;
        Assert.False(svc.Lookup(7, 1).SameRegion);
        Assert.Equal("EU", svc.Lookup(7, 1).Region);
    }

    [Fact]
    public void Leave_drops_a_pilot_immediately_and_four_cabs_on_one_ip_share_auto()
    {
        var geo = new ServerInfinite.PlayerList.MapGeoRegionLookup(new Dictionary<string, string> { ["198.51.100.9"] = "NA" });
        var s = new PlayerPresenceStore { RegionCode = () => "EU", Geo = geo };
        var ip = System.Net.IPAddress.Parse("198.51.100.9");
        for (uint i = 1; i <= 4; i++)
            s.Upsert(new PresenceReport { PilotId = i, Name = "C" + i, Region = "auto" }, 1, ip);
        var r = Build(s);
        Assert.Equal(4, r.Players.Count);
        Assert.All(r.Players, p => Assert.Equal("NA", p.Region));
        Assert.Equal("EU", r.Region);
        // with the cache wrapper, four lookups of the same IP hit the inner map once
        var cached = new ServerInfinite.PlayerList.CachedGeoRegionLookup(geo, () => DateTimeOffset.UnixEpoch);
        var s2 = new PlayerPresenceStore { RegionCode = () => "EU", Geo = cached };
        var before = geo.Calls;
        for (uint i = 1; i <= 4; i++)
            s2.Upsert(new PresenceReport { PilotId = 10 + i, Name = "D" + i, Region = "" }, 1, ip);
        Assert.Equal(before + 1, geo.Calls);
        Assert.All(Build(s2).Players, p => Assert.Equal("NA", p.Region));
        Assert.DoesNotContain(ServerInfinite.PlayerList.GeoRegion.Hash(ip), JsonSerializer.Serialize(Build(s2)));
        Assert.DoesNotContain("198.51.100", JsonSerializer.Serialize(Build(s2)));

        s.Leave(1, 2);
        Assert.DoesNotContain(Build(s).Players, p => p.Name == "C1");
        s.Upsert(new PresenceReport { PilotId = 2, Leave = true }, 3);
        Assert.DoesNotContain(Build(s).Players, p => p.Name == "C2");
    }

    [Fact]
    public void Cidr_file_maps_country_and_skips_private_and_loopback()
    {
        var dir = Directory.CreateTempSubdirectory("geo-");
        try
        {
            var file = Path.Combine(dir.FullName, "geo.txt");
            File.WriteAllText(file, "# comment\n203.0.113.0/24,US\n2001:db8::/32,JP\n198.51.100.0/24,TWN\n");
            var look = ServerInfinite.PlayerList.CidrFileGeoRegionLookup.Load(file);
            Assert.Equal("NA", look.RegionOf(System.Net.IPAddress.Parse("203.0.113.50")));
            Assert.Equal("JP", look.RegionOf(System.Net.IPAddress.Parse("2001:db8::1")));
            Assert.Equal("TWN", look.RegionOf(System.Net.IPAddress.Parse("198.51.100.2")));
            Assert.Equal("", look.RegionOf(System.Net.IPAddress.Loopback));
            Assert.Equal("", look.RegionOf(System.Net.IPAddress.Parse("192.168.1.10")));
            Assert.Equal("", look.RegionOf(System.Net.IPAddress.Parse("8.8.8.8")));
            Assert.True(ServerInfinite.PlayerList.GeoRegion.Unusable(System.Net.IPAddress.Parse("10.0.0.1")));
            Assert.False(ServerInfinite.PlayerList.GeoRegion.Unusable(System.Net.IPAddress.Parse("203.0.113.1")));
            var hash = ServerInfinite.PlayerList.GeoRegion.Hash(System.Net.IPAddress.Parse("203.0.113.1"));
            Assert.Equal(64, hash.Length);
            Assert.DoesNotContain("203", hash, StringComparison.OrdinalIgnoreCase);
        }
        finally { try { Directory.Delete(dir.FullName, true); } catch (IOException) { } }
    }

    [Fact]
    public void Range_file_maps_start_end_and_binary_searches()
    {
        var dir = Directory.CreateTempSubdirectory("geo-");
        try
        {
            var file = Path.Combine(dir.FullName, "geo.txt");
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("# start-end,CC");
            sb.AppendLine("0.0.0.0-0.255.255.255,ZZ"); // skipped: no badge
            sb.AppendLine("8.8.8.0-8.8.8.255,US");
            sb.AppendLine("51.15.0.0-51.15.127.255,NL");
            sb.AppendLine("168.95.0.0-168.95.255.255,TW");
            sb.AppendLine("2001:4860:: - 2001:4860:ffff:ffff:ffff:ffff:ffff:ffff,CA");
            sb.AppendLine("2606:4700:4700::-2606:4700:4700:ffff:ffff:ffff:ffff:ffff,US");
            // many adjacent /24s so a linear scan would still work, but this hits the mid/gap/end cases
            for (var i = 0; i < 256; i++)
                sb.AppendLine($"203.0.{i}.0-203.0.{i}.255,JP");
            sb.AppendLine("198.51.100.0/24,EU"); // CIDR still accepted in the same file
            File.WriteAllText(file, sb.ToString());
            var look = ServerInfinite.PlayerList.CidrFileGeoRegionLookup.Load(file);
            Assert.True(look.Count >= 256 + 5);
            Assert.Equal("NA", look.RegionOf(System.Net.IPAddress.Parse("8.8.8.8")));
            Assert.Equal("EU", look.RegionOf(System.Net.IPAddress.Parse("51.15.1.1")));
            Assert.Equal("TWN", look.RegionOf(System.Net.IPAddress.Parse("168.95.1.1")));
            Assert.Equal("NA", look.RegionOf(System.Net.IPAddress.Parse("2001:4860:4860::8888")));
            Assert.Equal("NA", look.RegionOf(System.Net.IPAddress.Parse("2606:4700:4700::1111")));
            Assert.Equal("JP", look.RegionOf(System.Net.IPAddress.Parse("203.0.0.1")));
            Assert.Equal("JP", look.RegionOf(System.Net.IPAddress.Parse("203.0.127.0")));
            Assert.Equal("JP", look.RegionOf(System.Net.IPAddress.Parse("203.0.255.255")));
            Assert.Equal("EU", look.RegionOf(System.Net.IPAddress.Parse("198.51.100.2")));
            Assert.Equal("", look.RegionOf(System.Net.IPAddress.Parse("9.9.9.9")));
            Assert.Equal("", look.RegionOf(System.Net.IPAddress.Parse("0.1.2.3"))); // ZZ
            Assert.Equal("NA", look.RegionOf(System.Net.IPAddress.Parse("::ffff:8.8.8.8")));
            Assert.Equal("", look.RegionOf(System.Net.IPAddress.Loopback));
            var path = ServerInfinite.PlayerList.CidrFileGeoRegionLookup.ResolvePath("", "/opt/exvs2-mm");
            Assert.Equal(Path.GetFullPath("/opt/exvs2-mm/Data/geoip-regions.txt"), path);
            Assert.Equal("/abs/geo.txt", ServerInfinite.PlayerList.CidrFileGeoRegionLookup.ResolvePath("/abs/geo.txt", "/opt"));
        }
        finally { try { Directory.Delete(dir.FullName, true); } catch (IOException) { } }
    }

    [Fact]
    public void Dbip_converted_file_if_present_maps_known_public_ips()
    {
        var path = FindGeoIpFile();
        if (path is null)
            return; // optional: only when tools/update-dbip-geoip.py has been run
        var look = ServerInfinite.PlayerList.CidrFileGeoRegionLookup.Load(path);
        Assert.True(look.Count > 100_000, "expected a full-world converted file, got " + look.Count);
        Assert.Equal("NA", look.RegionOf(System.Net.IPAddress.Parse("8.8.8.8")));
        Assert.Equal("NA", look.RegionOf(System.Net.IPAddress.Parse("9.9.9.9")));
        Assert.Equal("AUS", look.RegionOf(System.Net.IPAddress.Parse("1.1.1.1"))); // Cloudflare anycast, AU in Lite
        Assert.Equal("AUS", look.RegionOf(System.Net.IPAddress.Parse("1.0.0.1")));
        Assert.Equal("NA", look.RegionOf(System.Net.IPAddress.Parse("2001:4860:4860::8888"))); // Lite: CA, still NA
        Assert.Equal("NA", look.RegionOf(System.Net.IPAddress.Parse("2606:4700:4700::1111")));
        Assert.Equal("TWN", look.RegionOf(System.Net.IPAddress.Parse("168.95.1.1")));
        Assert.Equal("EU", look.RegionOf(System.Net.IPAddress.Parse("51.15.1.1")));
        Assert.Equal("", look.RegionOf(System.Net.IPAddress.Loopback));
        Assert.Equal("", look.RegionOf(System.Net.IPAddress.Parse("10.0.0.1")));
        Assert.Equal("", look.RegionOf(System.Net.IPAddress.Parse("192.168.1.10")));
    }

    private static string? FindGeoIpFile()
    {
        var env = Environment.GetEnvironmentVariable("EXVS2_GEOIP_FILE");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, "Data", "geoip-regions.txt");
            if (File.Exists(p)) return p;
        }
        return null;
    }
}
