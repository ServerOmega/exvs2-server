using Exvs2.Master.Protocol;
using Xunit;

namespace MasterServer.Tests;

public class BanLogLoadTests
{
    [Fact]
    public void DamagedFile_ThrowsInsteadOfStartingEmpty()
    {
        var dir = Directory.CreateTempSubdirectory("ban-load-").FullName;
        try
        {
            var path = Path.Combine(dir, "moderation.json");
            var log = BanLog.Load(path, "mst-0011223344556677");
            Assert.True(log.Add(BanLog.ScopeMaster, BanLog.KindCardBan, "TESTCARD01", "Cheating", null).Ok);
            File.WriteAllText(path, "{ broken");
            Assert.Throws<InvalidDataException>(() => BanLog.Load(path, "mst-0011223344556677"));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
