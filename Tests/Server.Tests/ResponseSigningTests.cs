using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using ServerInfinite.Middlewares;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-11-27 plan §6] Signed matchmaker replies (X-MM-Sig / X-MM-Key) and the identity descriptor.</summary>
public sealed class ResponseSigningTests
{
    private const string Nonce = "AAECAwQFBgcICQoLDA0ODw";
    private static readonly FedKey Key = FedKey.Create();

    private sealed record Result(int Status, byte[] Body, string? Sig, string? KeyB64, bool SawBody);

    private static async Task<Result> Run(string method, string target, byte[] reqBody, string? nonce, int status = 200, string reply = "{\"ok\":true}", bool on = true, ResponseSigner? signer = null)
    {
        var cfg = new CardServerConfig(); cfg.Security.SignResponses = on;
        var sawBody = false;
        var mw = new ResponseSigningMiddleware(async ctx =>
        {
            using var ms = new MemoryStream(); await ctx.Request.Body.CopyToAsync(ms);
            sawBody = ms.ToArray().SequenceEqual(reqBody);
            ctx.Response.StatusCode = status;
            await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(reply));
        }, signer ?? new ResponseSigner(Key), Options.Create(cfg));
        var c = new DefaultHttpContext();
        c.Request.Method = method;
        var q = target.IndexOf('?');
        c.Request.Path = q < 0 ? target : target[..q];
        if (q >= 0) c.Request.QueryString = new QueryString(target[q..]);
        c.Features.Get<IHttpRequestFeature>()!.RawTarget = target;
        c.Request.Body = new MemoryStream(reqBody);
        c.Request.ContentLength = reqBody.Length;
        if (nonce != null) c.Request.Headers[ResponseSigningMiddleware.NonceHeader] = nonce;
        var outBody = new MemoryStream();
        c.Response.Body = outBody;
        await mw.InvokeAsync(c);
        return new Result(c.Response.StatusCode, outBody.ToArray(), c.Response.Headers[ResponseSigningMiddleware.SigHeader].ToString() is { Length: > 0 } s ? s : null,
            c.Response.Headers[ResponseSigningMiddleware.KeyHeader].ToString() is { Length: > 0 } k ? k : null, sawBody);
    }

    /// <summary>What the Client does: rebuild the signed string from its own request and the reply, and check it.</summary>
    private static bool ClientVerifies(Result r, string method, string target, byte[] reqBody, string nonce, byte[]? spki = null)
    {
        if (r.Sig is null || r.KeyB64 is null) return false;
        var p = r.Sig.Split('.');
        if (p.Length != 4 || p[0] != "v1") return false;
        var key = FedB64.FromUrl(r.KeyB64)!;
        if (spki != null && !key.SequenceEqual(spki)) return false;
        if (FedKey.IdOf(key) != p[1]) return false;
        var s = ResponseSigningMiddleware.SignedString(method, target, r.Status, long.Parse(p[2]), nonce, reqBody, r.Body);
        return FedKey.Verify(key, Encoding.UTF8.GetBytes(s), p[3]);
    }

    [Theory]
    [InlineData("POST", "/match")]
    [InlineData("GET", "/tag/keys/info?pilot=12")]
    [InlineData("GET", "/leaderboard/class-solo?region=NA")]
    public async Task Reply_signature_verifies_for_match_tag_and_leaderboard(string method, string target)
    {
        var body = method == "POST" ? new byte[] { 8, 1, 16, 2 } : Array.Empty<byte>();
        var r = await Run(method, target, body, Nonce);
        Assert.True(r.SawBody);   // the controller still reads the request body
        Assert.Equal(Key.ServerId, r.Sig!.Split('.')[1]);
        Assert.True(ClientVerifies(r, method, target, body, Nonce, Key.PublicSpki));
    }

    [Fact]
    public async Task A_different_nonce_fails()
    {
        var r = await Run("POST", "/match", new byte[] { 1 }, Nonce);
        Assert.False(ClientVerifies(r, "POST", "/match", new byte[] { 1 }, "ZZECAwQFBgcICQoLDA0ODw"));
    }

    [Fact]
    public async Task A_tampered_reply_or_request_or_status_fails()
    {
        var req = new byte[] { 1, 2, 3 };
        var r = await Run("POST", "/match", req, Nonce);
        Assert.True(ClientVerifies(r, "POST", "/match", req, Nonce));
        Assert.False(ClientVerifies(r with { Body = Encoding.UTF8.GetBytes("{\"ok\":false}") }, "POST", "/match", req, Nonce));
        Assert.False(ClientVerifies(r, "POST", "/match", new byte[] { 1, 2, 4 }, Nonce));
        Assert.False(ClientVerifies(r with { Status = 500 }, "POST", "/match", req, Nonce));
        Assert.False(ClientVerifies(r, "POST", "/mms", req, Nonce));
    }

    [Fact]
    public async Task Another_key_fails_the_pin()
    {
        var r = await Run("GET", "/status", Array.Empty<byte>(), Nonce, signer: new ResponseSigner(FedKey.Create()));
        Assert.True(ClientVerifies(r, "GET", "/status", Array.Empty<byte>(), Nonce));
        Assert.False(ClientVerifies(r, "GET", "/status", Array.Empty<byte>(), Nonce, Key.PublicSpki));
    }

    [Fact]
    public async Task Errors_are_signed_too()
    {
        var r = await Run("POST", "/match", Array.Empty<byte>(), Nonce, status: 429, reply: "slow down");
        Assert.True(ClientVerifies(r, "POST", "/match", Array.Empty<byte>(), Nonce));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("short")]
    [InlineData("has spaces in it but long enough")]
    public async Task No_or_bad_nonce_gets_no_header_and_same_body(string? nonce)
    {
        var r = await Run("GET", "/status", Array.Empty<byte>(), nonce);
        Assert.Null(r.Sig); Assert.Null(r.KeyB64);
        Assert.Equal("{\"ok\":true}", Encoding.UTF8.GetString(r.Body));
    }

    [Fact]
    public async Task SignResponses_false_sends_no_header()
    {
        var r = await Run("GET", "/status", Array.Empty<byte>(), Nonce, on: false);
        Assert.Null(r.Sig);
    }

    [Theory]
    [InlineData("/ui/card/getAll")]
    [InlineData("/fed/v1/tickets")]
    public async Task Operator_and_federation_paths_are_not_signed(string path)
    {
        var r = await Run("GET", path, Array.Empty<byte>(), Nonce);
        Assert.Null(r.Sig);
    }

    [Fact]
    public void Descriptor_is_self_signed_and_rotation_proof_verifies()
    {
        var oldKey = FedKey.Create(); var newKey = FedKey.Create();
        var d = new ResponseSigner(newKey, oldKey).Descriptor(DateTimeOffset.UtcNow);
        Assert.Equal(newKey.ServerId, (string?)d["serverId"]);
        var spki = FedB64.FromUrl((string?)d["spki"])!;
        Assert.True(FedKey.Verify(spki, FedCanonical.Bytes(d), (string?)d["sig"]));
        Assert.True(FedKey.Verify(FedB64.FromUrl((string?)d["prev"])!, ResponseSigner.RotationString((string)d["spki"]!), (string?)d["prevSig"]));
        Assert.False(FedKey.Verify(FedKey.Create().PublicSpki, ResponseSigner.RotationString((string)d["spki"]!), (string?)d["prevSig"]));
        var plain = new ResponseSigner(newKey).Descriptor(DateTimeOffset.UtcNow);
        Assert.Null(plain["prev"]);
    }

    [Fact]
    public void Identity_file_is_kept_and_rotation_keeps_the_old_key_as_prev()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mmsign-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "identity.key");
            var a = ResponseSigner.Load(path);
            Assert.Equal(a.ServerId, ResponseSigner.Load(path).ServerId);   // same id after a restart
            var next = ResponseSigner.Rotate(path);
            var b = ResponseSigner.Load(path);
            Assert.Equal(next, b.ServerId);
            var d = b.Descriptor(DateTimeOffset.UtcNow);
            Assert.Equal(a.PublicB64, (string?)d["prev"]);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void Identity_cli_shows_and_rotates_without_printing_the_private_key()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mm-idcli-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var o = new StringWriter();
            Assert.Equal(66, IdentityCli.Run(new[] { "show" }, dir, o));
            Assert.False(File.Exists(Path.Combine(dir, IdentityCli.DefaultKey)));   // show never creates a key
            var keyPath = Path.Combine(dir, IdentityCli.DefaultKey);
            var first = ResponseSigner.Load(keyPath).ServerId;
            var priv = File.ReadAllText(keyPath).Trim();
            o = new StringWriter();
            Assert.Equal(0, IdentityCli.Run(new[] { "show" }, dir, o));
            Assert.Contains(first, o.ToString());
            Assert.DoesNotContain(priv, o.ToString());
            o = new StringWriter();
            Assert.Equal(0, IdentityCli.Run(new[] { "rotate" }, dir, o));
            var second = ResponseSigner.Load(keyPath).ServerId;
            Assert.NotEqual(first, second);
            Assert.Contains(second, o.ToString());
            Assert.True(File.Exists(Path.ChangeExtension(keyPath, ".prev")));
            Assert.Equal(64, IdentityCli.Run(new[] { "bogus" }, dir, new StringWriter()));
        }
        finally { Directory.Delete(dir, true); }
    }
}
