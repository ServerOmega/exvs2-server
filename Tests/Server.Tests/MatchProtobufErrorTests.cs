using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using nue.protocol.mms;
using ProtoBuf;
using ServerInfinite.Middlewares;
using Xunit;

namespace Server.Tests;

/// <summary>
/// Garbage or zero-filled POST /match bodies must be HTTP 400, not 500, and must not trip a
/// Kestrel "Reading is already in progress" body-drain error.
/// </summary>
public sealed class MatchProtobufErrorTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        var b = WebApplication.CreateBuilder();
        b.Logging.ClearProviders();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Services.AddControllers(o => o.Filters.Add<ProtobufExceptionFilter>())
            .AddApplicationPart(typeof(MatchProtobufErrorTests).Assembly)
            .AddProtoBufNet();
        _app = b.Build();
        _app.UseProtobufExceptionGuard();
        _app.MapControllers();
        await _app.StartAsync();
        var addr = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _http = new HttpClient { BaseAddress = new Uri(addr.TrimEnd('/') + "/") };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
    }

    private static ByteArrayContent Body(byte[] bytes, string type = "application/x-protobuf")
    {
        var c = new ByteArrayContent(bytes);
        c.Headers.ContentType = new MediaTypeHeaderValue(type);
        return c;
    }

    [Theory]
    [InlineData("/match")]
    [InlineData("/mms")]
    public async Task GarbageProtobufReturns400(string path)
    {
        var res = await _http.PostAsync(path, Body("this is not protobuf"u8.ToArray()));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Theory]
    [InlineData("/match")]
    [InlineData("/mms")]
    public async Task ZeroFilledProtobufReturns400(string path)
    {
        var res = await _http.PostAsync(path, Body(new byte[2048]));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Theory]
    [InlineData("/match")]
    [InlineData("/mms")]
    public async Task TruncatedProtobufNever500(string path)
    {
        // [2026-11-22 bug hunt] a request cut off mid-message makes protobuf-net throw EndOfStreamException (not a
        // ProtoException): that must be a 400 too, at every cut point
        var req = new Request
        {
            Type = MethodType.CheckMatching, RequestId = "truncated-request-id",
            check_matching = new Request.CheckMatching { NodeId = 123456789, CheckAt = 1763850000 },
        };
        using var ms = new MemoryStream();
        Serializer.Serialize(ms, req);
        var full = ms.ToArray();
        var rnd = new Random(7);
        for (var cut = 1; cut < full.Length; cut++)
        {
            var res = await _http.PostAsync(path, Body(full[..cut]));
            Assert.True(res.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.OK, $"cut {cut}/{full.Length}: {(int)res.StatusCode}");
        }
        for (var i = 0; i < 200; i++)
        {
            var junk = new byte[rnd.Next(1, 64)];
            rnd.NextBytes(junk);
            var res = await _http.PostAsync(path, Body(junk));
            Assert.True(res.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.OK, $"random {Convert.ToHexString(junk)}: {(int)res.StatusCode}");
        }
    }

    [Fact]
    public async Task ValidPingStillSucceeds()
    {
        var req = new Request { Type = MethodType.Ping, RequestId = "t" };
        using var ms = new MemoryStream();
        Serializer.Serialize(ms, req);
        var res = await _http.PostAsync("/match", Body(ms.ToArray()));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }
}

[ApiController]
public sealed class MatchProtobufProbeController : ControllerBase
{
    [Route("match")]
    [Route("mms")]
    [HttpPost]
    [Produces("application/protobuf")]
    [Consumes("application/protobuf", "application/x-protobuf", "application/octet-stream")]
    public IActionResult Post([FromBody] Request request) =>
        request == null ? BadRequest() : Ok();
}
