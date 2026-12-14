using ServerInfinite.Common;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-12-13 log retention] Old log files go, nothing else does.</summary>
public sealed class LogRetentionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "logret-" + Guid.NewGuid().ToString("n"));
    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    public LogRetentionTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private string Put(string rel, int ageDays, int bytes = 100)
    {
        var p = Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, new byte[bytes]);
        File.SetLastWriteTimeUtc(p, Now.AddDays(-ageDays));
        return p;
    }

    [Fact]
    public void Defaults_AreFourteenDays_EverySixHours_OnlyLogs()
    {
        var c = new LogRetentionConfigurations();
        Assert.True(c.Enabled);
        Assert.Equal(14, c.RetentionDays);
        Assert.Equal(6, c.CleanupIntervalHours);
        Assert.Equal("./Logs", c.Directories);
        Assert.Equal(14, new CardServerConfig().Logs.RetentionDays);
    }

    [Fact]
    public void DeletesOnlyLogFilesOlderThanTheLimit_AndCountsBytes()
    {
        var oldTxt = Put("Logs/log-20261101.txt", 40, 1000);
        var oldEv = Put("Logs/events/events-20261105.jsonl", 38, 500);
        var edge = Put("Logs/log-20261130.txt", 13);
        var fresh = Put("Logs/log-20261213.txt", 0);
        var salt = Put("Logs/events/.salt", 400);
        var other = Put("Logs/notes.bin", 400);
        var r = LogRetention.Run(_root, "./Logs", "*.txt;*.log;*.jsonl", 14, Now);
        Assert.Equal(2, r.FilesDeleted);
        Assert.Equal(1500, r.BytesFreed);
        Assert.False(File.Exists(oldTxt)); Assert.False(File.Exists(oldEv));
        Assert.True(File.Exists(edge)); Assert.True(File.Exists(fresh)); Assert.True(File.Exists(salt)); Assert.True(File.Exists(other));
        Assert.Equal(2, r.FilesKept);
    }

    [Fact]
    public void ZeroDays_KeepsEverything()
    {
        var f = Put("Logs/log-old.txt", 900);
        var r = LogRetention.Run(_root, "./Logs", "*.txt", 0, Now);
        Assert.Equal(0, r.FilesDeleted);
        Assert.True(File.Exists(f));
    }

    [Theory]
    [InlineData("./Data")]
    [InlineData("./Configurations")]
    [InlineData("./Certificates")]
    [InlineData("./wwwroot")]
    [InlineData(".")]
    [InlineData("./")]
    [InlineData("..")]
    [InlineData("../elsewhere")]
    [InlineData("/tmp")]
    public void NeverTouchesProtectedOrOutsideFolders(string dir)
    {
        var data = Put("Data/federation/matchlog/matchlog-1.jsonl", 500);
        var cfg = Put("Configurations/server.json.bak.txt", 500);
        var cert = Put("Certificates/x.log", 500);
        var www = Put("wwwroot/a.txt", 500);
        var top = Put("old.log", 500);
        var outside = Path.Combine(Path.GetDirectoryName(_root)!, "elsewhere-" + Guid.NewGuid().ToString("n") + ".log");
        File.WriteAllBytes(outside, new byte[10]); File.SetLastWriteTimeUtc(outside, Now.AddDays(-900));
        try
        {
            var r = LogRetention.Run(_root, dir, "*.txt;*.log;*.jsonl", 14, Now);
            Assert.Equal(0, r.FilesDeleted);
            foreach (var f in new[] { data, cfg, cert, www, top, outside }) Assert.True(File.Exists(f), f);
        }
        finally { File.Delete(outside); }
    }

    [Fact]
    public void PatternsWithPathPartsAreIgnored_AndNestedLogFoldersAreCleaned()
    {
        var nested = Put("Logs/sub/deeper/a.log", 60);
        var p = Put("Logs/keep.txt", 60);
        var r = LogRetention.Run(_root, "./Logs", "../*.txt;sub/*.log", 14, Now);
        Assert.Equal(0, r.FilesDeleted);
        Assert.True(File.Exists(nested)); Assert.True(File.Exists(p));
        var r2 = LogRetention.Run(_root, "./Logs", "*.log", 14, Now);
        Assert.Equal(1, r2.FilesDeleted);
        Assert.False(File.Exists(nested)); Assert.True(File.Exists(p));
    }

    [Fact]
    public void ASymlinkedFileOrFolder_IsNotFollowed()
    {
        var target = Put("Data/real.log", 500);
        try
        {
            Directory.CreateDirectory(Path.Combine(_root, "Logs"));
            File.CreateSymbolicLink(Path.Combine(_root, "Logs", "link.log"), target);
            Directory.CreateSymbolicLink(Path.Combine(_root, "Logs", "linkdir"), Path.Combine(_root, "Data"));
        }
        catch (Exception) { return; }   // no symlink rights on this machine
        var r = LogRetention.Run(_root, "./Logs", "*.log", 14, Now);
        Assert.True(File.Exists(target));
        Assert.Equal(0, r.FilesDeleted);
    }

    [Fact]
    public void ARunIsIdempotent_AndAMissingFolderIsSkipped()
    {
        Put("Logs/a.log", 99);
        var r1 = LogRetention.Run(_root, "./Logs;./NoSuchFolder", "*.log", 14, Now);
        Assert.Equal(1, r1.FilesDeleted); Assert.Equal(1, r1.FoldersSkipped);
        var r2 = LogRetention.Run(_root, "./Logs;./NoSuchFolder", "*.log", 14, Now);
        Assert.Equal(0, r2.FilesDeleted);
    }
}
