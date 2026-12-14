using System.Text.Json;
using Exvs2.Master.Protocol;
using Exvs2.Master.Registry;
using Xunit;

namespace MasterServer.Tests;

/// <summary>[2026-12-13 master-list peers] List rows carry the federation id of the server's own verified descriptor.</summary>
public class FedIdListTests
{
    [Fact]
    public void Public_rows_carry_the_federation_id_and_omit_it_when_unknown()
    {
        var with = ServerRegistry.ToPublic(new ServerRegistry.Entry { Id = "srv-a", FedId = "srv1-abcdefghijklmnopqrst" });
        Assert.Equal("srv1-abcdefghijklmnopqrst", with.FedId);
        Assert.Contains("\"fedId\":\"srv1-abcdefghijklmnopqrst\"", JsonSerializer.Serialize(with));
        var without = ServerRegistry.ToPublic(new ServerRegistry.Entry { Id = "srv-b" });
        Assert.Null(without.FedId);
        Assert.DoesNotContain("fedId", JsonSerializer.Serialize(without));
    }
}
