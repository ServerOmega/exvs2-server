using System.Text;
using Microsoft.AspNetCore.Http;
using ServerInfinite.Handlers.Upload;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-11-24 security audit M6] Upload names stay inside their folder; bodies are capped.</summary>
public class UploadSafetyTests
{
    [Theory]
    [InlineData("1700000000", true)]
    [InlineData("20261124_1530-01", true)]
    [InlineData("..\\..\\x", false)]
    [InlineData("../x", false)]
    [InlineData("a/b", false)]
    [InlineData("C:x", false)]
    [InlineData("", false)]
    [InlineData("x.json", false)]
    public void ReplayTimeNames(string s, bool ok) => Assert.Equal(ok, UploadSafety.IsToken(s));

    [Theory]
    [InlineData("0", true)]
    [InlineData("12345", true)]
    [InlineData("12a", false)]
    [InlineData("-1", false)]
    [InlineData("123456789012345678901", false)]
    public void Ids(string s, bool ok) => Assert.Equal(ok, UploadSafety.IsId(s));

    [Fact]
    public void PathInside_RefusesEverythingThatLeavesTheFolder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "up-" + Guid.NewGuid().ToString("N"));
        Assert.Equal(Path.Combine(Path.GetFullPath(dir), "0_123.json"), UploadSafety.PathInside(dir, "0_123.json"));
        Assert.Null(UploadSafety.PathInside(dir, "../0_123.json"));
        Assert.Null(UploadSafety.PathInside(dir, "..\\0_123.json"));
        Assert.Null(UploadSafety.PathInside(dir, "0_..json"));
        Assert.Null(UploadSafety.PathInside(dir, "/etc/passwd"));
        Assert.Null(UploadSafety.PathInside(dir, "C:\\x.json"));
        Assert.Null(UploadSafety.PathInside(dir, ""));
    }

    [Fact]
    public async Task ReadBody_CapsTheSize_EvenWithoutContentLength()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Body = new MemoryStream(new byte[1000]);
        var ex = await Assert.ThrowsAsync<BadHttpRequestException>(() => UploadSafety.ReadBodyAsync(ctx.Request, 999, default));
        Assert.Equal(413, ex.StatusCode);
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        Assert.Equal(2, (await UploadSafety.ReadBodyAsync(ctx.Request, 999, default)).Length);
        ctx.Request.ContentLength = 5000;
        await Assert.ThrowsAsync<BadHttpRequestException>(() => UploadSafety.ReadBodyAsync(ctx.Request, 999, default));
    }
}
