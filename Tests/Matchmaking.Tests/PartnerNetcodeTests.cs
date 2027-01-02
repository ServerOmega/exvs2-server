using System.Text;
using System.Text.Json.Nodes;
using nue.protocol.mms;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

public class PartnerNetcodeTests
{
    private const uint Mix = 23;
    private const string Version = "exvs2-client/0.1.0-pre.12", Profile = "n1-edacb8144e32f16e";
    private static readonly DllSet Dlls = new(new string('a', 64), new string('b', 64), new string('c', 64));
    private static readonly NetcodeStatus Good = new(null, true, true, true, true, Version);

    private sealed class Fixture
    {
        public readonly FedWorld W = new();
        public readonly FedServer LeaderHome, PartnerHome;
        public readonly Dictionary<uint, NetcodeStatus> LeaderPresence = new(), PartnerPresence = new();
        public Request.EntryMatching Team = null!;
        public uint LeaderAm => Team.Myplayer.BanapassportAmId;
        public uint PartnerAm => Team.Groups[0].Player.BanapassportAmId;

        public Fixture(bool leaderHosts)
        {
            LeaderHome = W.Add("leader", 101, crossAfter: 0, mmTweak: mm => Configure(mm, LeaderPresence));
            PartnerHome = W.Add("partner", 303, crossAfter: 0, mmTweak: mm => Configure(mm, PartnerPresence));
            W.Start();
            LeaderHome.Mm.FedMayHostWith = _ => leaderHosts;
            PartnerHome.Mm.FedMayHostWith = _ => !leaderHosts;
        }

        private void Configure(Matchmaker mm, Dictionary<uint, NetcodeStatus> presence)
        {
            mm.NetcodeStatusOf = am => presence.TryGetValue(am, out var status) ? status : null;
            mm.OwnPartnerNetcodeOf = am => presence.TryGetValue(am, out var status)
                ? new PartnerNetcodeEvidence(status, Profile, Dlls, 300) : null;
            mm.NetcodeProfileOf = am => presence.ContainsKey(am) ? Profile : null;
            mm.HookDllsOf = am => presence.ContainsKey(am) ? Dlls : DllSet.Empty;
            mm.PartnerNetcodeClock = W.Now;
            mm.RequireFileChecks = mm.RequireNetcodeActive = mm.RequireRemoteNetcode = true;
            mm.HookLockEnabled = true;
            mm.MinClientVersion = Version;
            mm.NoCpuPartner = mm.PairNeverCpu = mm.PairPracticeSearch = true;
            mm.MinimizeHumanWait = true;
        }

        private Request.EntryMatching Solo(FedServer server, Dictionary<uint, NetcodeStatus> presence, uint node, uint am)
        {
            presence[am] = Good;
            var entry = new Request.EntryMatching
            {
                ApplyId = 1, Myclient = FedWorld.Cl(node), Myplayer = new Player { BanapassportAmId = am },
                MatchingTimeout = 600, World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = Mix },
            };
            Assert.Equal(ErrorCode.Success, server.Mm.Entry(entry, W.Now() - 20));
            return entry;
        }

        public async Task Begin()
        {
            var a = Solo(LeaderHome, LeaderPresence, 7001, 2_010_777_339);
            Solo(LeaderHome, LeaderPresence, 7002, 2_010_777_340);
            var b = Solo(PartnerHome, PartnerPresence, 7003, 2_104_123_533);
            var c = Solo(PartnerHome, PartnerPresence, 7004, 2_104_123_534);
            await W.Pump(6);
            Assert.NotNull(W.Room(LeaderHome, a.Myclient.NodeId));
            Assert.NotNull(W.Room(LeaderHome, 7002));
            Assert.NotNull(W.Room(PartnerHome, b.Myclient.NodeId));
            Assert.NotNull(W.Room(PartnerHome, c.Myclient.NodeId));
            var view = LeaderHome.Mm.CurrentRoomOf(a.Myplayer.BanapassportAmId, W.Now())!;
            var side = Assert.Single(view.Seats, s => s.You).Side;
            var partner = new[] { b, c }.First(e => view.Seats.Any(s =>
                s.PilotKey == Matchmaker.SeatPilotKey(view.RoomId, e.Myplayer.BanapassportAmId) && s.Side != side));
            Team = new Request.EntryMatching
            {
                ApplyId = 2, Myclient = a.Myclient, Myplayer = a.Myplayer, MatchingTimeout = 600, World = a.World,
            };
            Team.Groups.Add(new Request.EntryMatching.Group { Client = partner.Myclient, Player = partner.Myplayer });
            W.Offset += 200;
        }

        public ErrorCode Enter() => LeaderHome.Mm.Entry(Team, W.Now());
        public async Task Admit()
        {
            Assert.Equal(ErrorCode.ErrMatchCondition, Enter());
            var query = Assert.Single(LeaderHome.Mm.PartnerNetcodeQueries(W.Now()));
            Assert.Equal(PartnerHome.Key.ServerId, query.Home);
            W.Offset += 4.1;
            await W.Pump(2);
            Assert.Equal(ErrorCode.Success, Enter());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Public_card_cross_home_teammate_requires_authentic_checks_before_entry(bool leaderHosts)
    {
        var f = new Fixture(leaderHosts);
        await f.Begin();
        Assert.False(f.LeaderHome.Mm.IsPeerCard(f.PartnerAm));
        await f.Admit();
        Assert.Contains(f.LeaderHome.Log, l => l.Contains("netcode-check:") && l.Contains("not_reported"));
        Assert.Null(f.LeaderHome.Mm.Check(f.Team.Myclient.NodeId, f.W.Now()).Room);
    }

    [Theory]
    [InlineData("exe", false)]
    [InlineData("net", false)]
    [InlineData("hook", false)]
    [InlineData("reader", false)]
    [InlineData("exe", null)]
    [InlineData("net", null)]
    [InlineData("hook", null)]
    [InlineData("reader", null)]
    public async Task Foreign_false_or_missing_check_still_refuses_the_whole_team(string field, bool? value)
    {
        var f = new Fixture(true);
        await f.Begin();
        f.PartnerPresence[f.PartnerAm] = field switch
        {
            "exe" => Good with { ExeOk = value },
            "net" => Good with { NetActive = value },
            "hook" => Good with { HookOk = value },
            _ => Good with { ReaderOk = value },
        };
        Assert.Equal(ErrorCode.ErrMatchCondition, f.Enter());
        await f.W.Pump(2);
        Assert.Equal(ErrorCode.ErrMatchCondition, f.Enter());
        if (value == false)
        {
            var code = field switch
            {
                "exe" => "exe_not_original", "net" => "netcode_off",
                "hook" => "hook_not_approved", _ => "reader_not_supported",
            };
            Assert.Contains(f.LeaderHome.Log, l => l.Contains("netcode-check:") && l.Contains(code));
        }
    }

    [Fact]
    public async Task Foreign_checks_renew_while_queued_and_card_out_revokes_them()
    {
        var f = new Fixture(true);
        await f.Begin();
        await f.Admit();
        for (var i = 0; i < 24; i++)
        {
            f.W.Offset += 4.1;
            await f.W.Pump(1);
            Assert.Equal(ErrorCode.Success, f.LeaderHome.Mm.Check(f.Team.Myclient.NodeId, f.W.Now()).Code);
        }
        f.PartnerPresence.Remove(f.PartnerAm);
        f.W.Offset += 4.1;
        await f.W.Pump(1);
        Assert.Equal(ErrorCode.MatchCanceled, f.LeaderHome.Mm.Check(f.Team.Myclient.NodeId, f.W.Now()).Code);
    }

    [Fact]
    public async Task Forged_reply_or_wrong_home_cannot_supply_checks()
    {
        var f = new Fixture(true);
        await f.Begin();
        Assert.Equal(ErrorCode.ErrMatchCondition, f.Enter());
        var query = Assert.Single(f.LeaderHome.Mm.PartnerNetcodeQueries(f.W.Now()));
        f.LeaderHome.Mm.NotePartnerNetcode("wrong-home", f.LeaderAm, f.PartnerAm, query.Revision,
            new PartnerNetcodeEvidence(Good, Profile, Dlls, 300), f.W.Now(), f.W.Now());
        Assert.Equal(ErrorCode.ErrMatchCondition, f.Enter());
        f.PartnerPresence[f.PartnerAm] = Good with { NetActive = false };
        var forged = new JsonObject
        {
            ["cards"] = new JsonArray(new JsonObject
            {
                ["pilot"] = f.PartnerAm, ["exe"] = true, ["net"] = true, ["hook"] = true, ["reader"] = true,
                ["remaining"] = 300.0, ["version"] = Version, ["profile"] = Profile,
                ["hookKey"] = Dlls.Hook, ["cardKey"] = Dlls.CardDll, ["lmKey"] = Dlls.LmDll,
            }),
        };
        f.W.Board.TamperReply = (path, body) => path.EndsWith("/partner-check")
            ? Encoding.UTF8.GetBytes(forged.ToJsonString()) : body;
        f.W.Offset += 4.1;
        await f.W.Pump(2);
        Assert.Equal(ErrorCode.ErrMatchCondition, f.Enter());
    }

    [Fact]
    public async Task Transport_failure_expires_existing_checks()
    {
        var f = new Fixture(true);
        await f.Begin();
        await f.Admit();
        f.W.Board.TamperReply = (path, body) => path.EndsWith("/partner-check")
            ? Encoding.UTF8.GetBytes("{\"cards\":[]}") : body;
        f.W.Offset += 31;
        await f.W.Pump(1);
        Assert.Equal(ErrorCode.MatchCanceled, f.LeaderHome.Mm.Check(f.Team.Myclient.NodeId, f.W.Now()).Code);
    }

    [Fact]
    public void Malformed_or_expired_wire_evidence_fails_closed()
    {
        Assert.Null(FederationNode.PartnerNetcodeFrom(new JsonObject { ["remaining"] = 0 }));
        Assert.NotNull(FederationNode.PartnerNetcodeFrom(new JsonObject { ["remaining"] = 30.0 }));
        Assert.Null(FederationNode.PartnerNetcodeFrom(new JsonObject { ["remaining"] = 30.0, ["exe"] = "true" }));
        Assert.Null(FederationNode.PartnerNetcodeFrom(new JsonObject { ["remaining"] = 30.0, ["version"] = 12 }));
    }

    [Fact]
    public async Task Pair_metadata_is_exported_and_survives_its_next_duo_room()
    {
        var f = new Fixture(true);
        await f.Begin();
        await f.Admit();
        var ticket = Assert.Single(f.LeaderHome.Mm.ExportTickets(f.W.Now()));
        Assert.Equal(new[] { Profile, Profile }, ticket.NetcodeProfiles);
        Assert.Equal(new[] { Version, Version }, ticket.ClientVersions);
        Assert.Equal(new[] { Dlls.Hook, Dlls.Hook }, ticket.HookKeys);
        Assert.Null(f.LeaderHome.Mm.OwnPartnerNetcode(f.PartnerAm));
        f.LeaderPresence[2_010_777_341] = f.LeaderPresence[2_010_777_342] = Good;
        var other = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = FedWorld.Cl(7101), Myplayer = new Player { BanapassportAmId = 2_010_777_341 },
            MatchingTimeout = 600, World = f.Team.World,
        };
        other.Groups.Add(new Request.EntryMatching.Group
        {
            Client = FedWorld.Cl(7102), Player = new Player { BanapassportAmId = 2_010_777_342 },
        });
        Assert.Equal(ErrorCode.Success, f.LeaderHome.Mm.Entry(other, f.W.Now()));
        Assert.NotNull(f.W.Room(f.LeaderHome, f.Team.Myclient.NodeId));
        Assert.NotNull(f.W.Room(f.LeaderHome, other.Myclient.NodeId));
        f.W.Offset += 200;
        f.Team.ApplyId++;
        await f.Admit();
    }

    [Fact]
    public async Task Fresh_local_false_status_is_not_masked_by_foreign_evidence()
    {
        var f = new Fixture(true);
        await f.Begin();
        await f.Admit();
        f.LeaderPresence[f.PartnerAm] = Good with { ExeOk = false };
        Assert.Equal(ErrorCode.ErrMatchCondition, f.Enter());
    }

    [Fact]
    public async Task Peer_without_partner_check_capability_remains_refused()
    {
        var f = new Fixture(true);
        await f.Begin();
        await f.W.Pump(1);
        var peer = Assert.Single(f.LeaderHome.Node.Peers);
        peer.Descriptor = peer.Descriptor! with
        {
            Caps = peer.Descriptor.Caps.Where(c => c != "fed-partner-check-v1").ToArray(),
        };
        Assert.Equal(ErrorCode.ErrMatchCondition, f.Enter());
        await f.W.Pump(2);
        Assert.Equal(ErrorCode.ErrMatchCondition, f.Enter());
    }

    [Fact]
    public void Home_snapshot_uses_original_presence_expiry_and_revokes_on_leave()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 17, ExeOk = true, NetActive = true,
            HookOk = true, ReaderOk = true, ClientVersion = Version }, 100);
        var evidence = Assert.IsType<PartnerNetcodeEvidence>(store.PartnerNetcodeOf(17, 185, 90));
        Assert.Equal(5, evidence.Remaining);
        Assert.Equal(Good, evidence.Status);
        Assert.Null(store.PartnerNetcodeOf(17, 190, 90));
        store.Leave(17, 186);
        Assert.Null(store.PartnerNetcodeOf(17, 186, 90));
    }

    [Fact]
    public async Task Duplicate_member_node_does_not_throw_or_bypass_the_gate()
    {
        var f = new Fixture(true);
        await f.Begin();
        f.Team.Groups[0].Client.NodeId = f.Team.Myclient.NodeId;
        Assert.Equal(ErrorCode.ErrMatchCondition, f.Enter());
    }

    [Fact]
    public async Task Strict_remote_home_accepts_the_admitted_duos_exported_builds()
    {
        var f = new Fixture(false);
        await f.Begin();
        await f.Admit();
        f.PartnerPresence[2_104_123_535] = f.PartnerPresence[2_104_123_536] = Good;
        var other = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = FedWorld.Cl(7201), Myplayer = new Player { BanapassportAmId = 2_104_123_535 },
            MatchingTimeout = 600, World = f.Team.World,
        };
        other.Groups.Add(new Request.EntryMatching.Group
        {
            Client = FedWorld.Cl(7202), Player = new Player { BanapassportAmId = 2_104_123_536 },
        });
        Assert.Equal(ErrorCode.Success, f.PartnerHome.Mm.Entry(other, f.W.Now()));
        await f.W.Pump(4);
        var room = f.W.Room(f.LeaderHome, f.Team.Myclient.NodeId);
        Assert.NotNull(room);
        Assert.Equal(room.RoomId, f.W.Room(f.PartnerHome, other.Myclient.NodeId)!.RoomId);
    }

    [Fact]
    public async Task A_second_leaders_pending_lookup_does_not_displace_an_admitted_pair()
    {
        var f = new Fixture(true);
        await f.Begin();
        await f.Admit();
        var other = new Request.EntryMatching
        {
            ApplyId = 2, Myclient = FedWorld.Cl(7002), Myplayer = new Player { BanapassportAmId = 2_010_777_340 },
            MatchingTimeout = 600, World = f.Team.World,
        };
        other.Groups.Add(new Request.EntryMatching.Group
        {
            Client = f.Team.Groups[0].Client, Player = f.Team.Groups[0].Player,
        });
        Assert.Equal(ErrorCode.ErrMatchCondition, f.LeaderHome.Mm.Entry(other, f.W.Now()));
        Assert.Equal(ErrorCode.Success, f.LeaderHome.Mm.Check(f.Team.Myclient.NodeId, f.W.Now()).Code);
    }

    [Fact]
    public async Task A_reply_to_a_replaced_membership_cannot_validate_the_new_binding()
    {
        var f = new Fixture(true);
        await f.Begin();
        Assert.Equal(ErrorCode.ErrMatchCondition, f.Enter());
        var query = Assert.Single(f.LeaderHome.Mm.PartnerNetcodeQueries(f.W.Now()));
        var replacement = FedWorld.Cl(7501);
        replacement.PcbSerial = f.Team.Myclient.PcbSerial;
        f.Team.Myclient = replacement;
        Assert.Equal(ErrorCode.ErrMatchCondition, f.Enter());
        f.LeaderHome.Mm.NotePartnerNetcode(f.PartnerHome.Key.ServerId, f.LeaderAm, f.PartnerAm, query.Revision,
            new PartnerNetcodeEvidence(Good, Profile, Dlls, 300), f.W.Now(), f.W.Now());
        Assert.Equal(ErrorCode.ErrMatchCondition, f.Enter());
    }
}
