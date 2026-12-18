using Microsoft.Extensions.Configuration;
using nue.protocol.mms;
using ServerInfinite.Handlers.Match;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

public sealed class FixedRegroupWireTests
{
    private static Request.EntryMatching Entry(uint node, uint apply = 1, uint partner = 0, bool cpu = false)
    {
        static Client Cab(uint id, bool human) => new()
        {
            NodeId = id, PcbSerial = human ? $"synthetic-{id}" : Matchmaker.NpcSerial, LocId = "synthetic",
            GlobalIpaddress = "192.0.2." + (id % 250), GlobalPort = 48001, LocalPort = 48001,
            Properties = { new Client.Property { PropertyId = 0, PropertyValue = human ? "Y" : "N" } },
        };
        var e = new Request.EntryMatching
        {
            Myclient = Cab(node, true), Myplayer = new Player { BanapassportAmId = node + 100000 },
            ApplyId = apply, MatchingTimeout = 150,
            World = new World { MuchaGameId = "synthetic", Version = 1, WorldId = 7 },
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 900 });
        if (partner != 0 || cpu)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cab(cpu ? node + 1 : partner, !cpu),
                Player = new Player { BanapassportAmId = cpu ? 0u : partner + 100000 } });
        return e;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RealCheckHandlerProtobufKeepsBothPollersApplyAndSameHumanRoster(bool enabled)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OnlineMatching:RegroupFixedPartners"] = enabled.ToString(),
            ["OnlineMatching:FixedRegroupWindowSeconds"] = "20",
            ["OnlineMatching:FixedRegroupHoldSeconds"] = "6",
        }).Build();
        var cfg = new CardServerConfig(); config.Bind(cfg);
        var opt = cfg.OnlineMatching;
        var mm = new Matchmaker(allowPartial: false, seed: 1)
        {
            RegroupFixedPartners = opt.RegroupFixedPartners, FixedRegroupHoldSeconds = opt.FixedRegroupHoldSeconds,
            FixedRegroupWindowSeconds = opt.FixedRegroupWindowSeconds, StaleAfter = 1000, NoCpuPartner = true,
            MinimizeHumanWait = true, CpuPartnerCancelSeconds = 5, CardIn = (_, _) => true,
        };
        var now = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        mm.Entry(Entry(10, partner: 20), now - 200);
        mm.Entry(Entry(30, partner: 40), now - 200);
        Assert.NotNull(mm.Check(10, now - 199).Room);
        mm.Check(30, now - 199);
        mm.Entry(Entry(10, 11, cpu: true), now - 3);
        mm.Entry(Entry(20, 27, cpu: true), now - 1);
        mm.Entry(Entry(50, partner: 60), now);
        var handler = new CheckMatchingCommandHandler(mm);
        async Task<Response> Check(uint node) => ProtoBuf.Serializer.DeepClone(await handler.Handle(
            new CheckMatchingCommand(new Request
            {
                Type = MethodType.CheckMatching, RequestId = "synthetic-request",
                check_matching = new Request.CheckMatching { NodeId = node },
            }), CancellationToken.None));
        var a = await Check(10); var b = await Check(20);
        Assert.Equal(ErrorCode.Success, a.Code); Assert.Equal(ErrorCode.Success, b.Code);
        if (!enabled)
        {
            Assert.Empty(a.check_matching.Clients); Assert.Empty(b.check_matching.Clients);
            return;
        }
        Assert.Equal(11u, a.check_matching.ApplyId); Assert.Equal(27u, b.check_matching.ApplyId);
        Assert.NotEqual(0u, a.check_matching.RoomId);
        Assert.Equal(a.check_matching.RoomId, b.check_matching.RoomId);
        Assert.Equal(4, a.check_matching.Clients.Count);
        Assert.All(a.check_matching.Clients, x => Assert.True(Matchmaker.Unit.IsHuman(x.Client)));
        Assert.Equal(a.check_matching.Clients.Select(x => (x.GroupId, x.Client.NodeId)),
            b.check_matching.Clients.Select(x => (x.GroupId, x.Client.NodeId)));
        Assert.Equal(a.check_matching.Clients.Single(x => x.Client.NodeId == 10).GroupId,
            a.check_matching.Clients.Single(x => x.Client.NodeId == 20).GroupId);
        // This verifies the actual reply's wire shape, not that GAME accepted it.
    }

    [Fact]
    public void MissingConfigLeavesRegroupOnByDefault()
    {
        var cfg = new CardServerConfig();
        Assert.True(cfg.OnlineMatching.RegroupFixedPartners);
        Assert.True(new Matchmaker().RegroupFixedPartners);
        Assert.Equal(20, cfg.OnlineMatching.FixedRegroupWindowSeconds);
        Assert.Equal(6, cfg.OnlineMatching.FixedRegroupHoldSeconds);
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void ExplicitConfigValueIsHonored(string value, bool expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OnlineMatching:RegroupFixedPartners"] = value,
        }).Build();
        var cfg = new CardServerConfig();
        config.Bind(cfg);
        Assert.Equal(expected, cfg.OnlineMatching.RegroupFixedPartners);
    }
}
