using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Middlewares;

/// <summary>
/// [2026-11-27 plan §6] Signed matchmaker replies. When a request carries <c>X-MM-Nonce</c> (the Client sends 16 random
/// bytes, base64url), the reply gets
/// <c>X-MM-Sig: v1.{serverId}.{unix time}.{sig}</c> and <c>X-MM-Key: {SPKI base64url}</c>. The signature is ES256 (P1363)
/// with this server's identity key (the federation identity key, so one fingerprint for Clients and peers) over
/// <see cref="SignedString"/>: method, raw path and query, status, time, the Client's nonce and the SHA-256 of the
/// request and reply bodies. Requests without a nonce (game cabs, old Clients, browsers) are untouched.
/// A Client that pinned this key refuses changed or replayed replies; the operator pages are never signed (and stay LAN-only).
/// </summary>
public sealed class ResponseSigningMiddleware
{
    public const string NonceHeader = "X-MM-Nonce", SigHeader = "X-MM-Sig", KeyHeader = "X-MM-Key";
    /// <summary>Bodies above this are passed through unsigned (no matchmaker reply is near it).</summary>
    public const int MaxSignedBytes = 256 * 1024;
    private readonly RequestDelegate _next;
    private readonly ResponseSigner _signer;
    private readonly bool _on;

    public ResponseSigningMiddleware(RequestDelegate next, ResponseSigner signer, IOptions<CardServerConfig> options)
    {
        _next = next; _signer = signer; _on = options.Value.Security.SignResponses;
    }

    public static string SignedString(string method, string target, int status, long ts, string nonce, byte[] reqBody, ReadOnlySpan<byte> respBody) =>
        "exvs2-mm-resp-v1\n" + method.ToUpperInvariant() + "\n" + target + "\n" + status + "\n" + ts + "\n" + nonce + "\n" +
        Convert.ToHexString(SHA256.HashData(reqBody)).ToLowerInvariant() + "\n" + Convert.ToHexString(SHA256.HashData(respBody)).ToLowerInvariant();

    internal static bool ValidNonce(string? n) => n is { Length: >= 16 and <= 64 } && n.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool Skip(PathString p)
    {
        if (p.StartsWithSegments("/match") || p.StartsWithSegments("/mms") || p.StartsWithSegments("/tag")
            || p.StartsWithSegments("/status") || p.StartsWithSegments("/players") || p.StartsWithSegments("/leaderboard")
            || p.StartsWithSegments("/hub") || p.StartsWithSegments("/moderation/v1/check"))
            return false;
        return true;
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        var nonce = ctx.Request.Headers[NonceHeader].ToString();
        if (!_on || !ValidNonce(nonce) || Skip(ctx.Request.Path)) { await _next(ctx); return; }

        // Request body: read once (the security guard and controllers still see it).
        byte[] reqBody = Array.Empty<byte>();
        if (ctx.Request.ContentLength is > 0 || ctx.Request.Headers.TransferEncoding.Count > 0)
        {
            ctx.Request.EnableBuffering(bufferThreshold: 64 * 1024, bufferLimit: MaxSignedBytes);
            using var ms = new MemoryStream();
            try { await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted); }
            catch (IOException) { await _next(ctx); return; }
            reqBody = ms.ToArray();
            ctx.Request.Body.Position = 0;
        }
        var target = ctx.Features.Get<IHttpRequestFeature>()?.RawTarget is { Length: > 0 } raw ? raw : ctx.Request.Path + ctx.Request.QueryString;

        var original = ctx.Response.Body;
        using var buffer = new MemoryStream();
        ctx.Response.Body = buffer;
        try { await _next(ctx); }
        finally { ctx.Response.Body = original; }

        if (buffer.Length <= MaxSignedBytes && !ctx.Response.HasStarted)
        {
            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var body = new ReadOnlySpan<byte>(buffer.GetBuffer(), 0, (int)buffer.Length);
            var sig = _signer.Sign(Encoding.UTF8.GetBytes(SignedString(ctx.Request.Method, target, ctx.Response.StatusCode, ts, nonce, reqBody, body)));
            ctx.Response.Headers[SigHeader] = $"v1.{_signer.ServerId}.{ts}.{sig}";
            ctx.Response.Headers[KeyHeader] = _signer.PublicB64;
        }
        if (buffer.Length > 0 && !ctx.Response.HasStarted) ctx.Response.ContentLength = buffer.Length;
        buffer.Position = 0;
        await buffer.CopyToAsync(original, ctx.RequestAborted);
    }
}

/// <summary>
/// [2026-11-27 plan §6] The server identity used for signed replies: the federation identity key file (created on first
/// start even with federation off, so the fingerprint stays the same across restarts and deploys). A rotation keeps the
/// old key as <c>identity.prev</c>: the descriptor then carries <c>prev</c> and <c>prevSig</c> (the old key signing the new
/// key), so pinned Clients follow the move on their own.
/// </summary>
public sealed class ResponseSigner
{
    private readonly FedKey _key;
    private readonly FedKey? _prev;
    public string ServerId => _key.ServerId;
    public string PublicB64 => _key.PublicB64;
    public byte[] PublicSpki => _key.PublicSpki;

    public ResponseSigner(FedKey key, FedKey? prev = null) { _key = key; _prev = prev; }

    public static ResponseSigner Load(string keyPath, Action<string>? log = null)
    {
        var key = ServerInfinite.Federation.FedIdentityFile.LoadOrCreate(keyPath, log);
        var prevPath = Path.ChangeExtension(keyPath, ".prev");
        FedKey? prev = null;
        try { if (File.Exists(prevPath)) prev = FedKey.FromPkcs8(Convert.FromBase64String(File.ReadAllText(prevPath).Trim())); }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { log?.Invoke("identity: identity.prev unreadable, rotation proof not published"); }
        return new ResponseSigner(key, prev);
    }

    public string Sign(byte[] data) => _key.Sign(data);

    public static byte[] RotationString(string newSpkiB64) => Encoding.UTF8.GetBytes("exvs2-mm-rotate-v1\n" + newSpkiB64);

    /// <summary>GET /match/identity: a self-signed descriptor, plus the rotation proof when there is one.</summary>
    public JsonObject Descriptor(DateTimeOffset now)
    {
        var o = new JsonObject
        {
            ["v"] = 1,
            ["type"] = "exvs2.mm-identity",
            ["serverId"] = _key.ServerId,
            ["spki"] = _key.PublicB64,
            ["issuedAt"] = now.ToUnixTimeSeconds(),
        };
        if (_prev is not null)
        {
            o["prev"] = _prev.PublicB64;
            o["prevSig"] = _prev.Sign(RotationString(_key.PublicB64));
        }
        o["sig"] = _key.Sign(FedCanonical.Bytes(o));
        return o;
    }

    /// <summary>Make a new identity key; the current one becomes identity.prev (the previous prev is dropped). Restart to use it.</summary>
    public static string Rotate(string keyPath)
    {
        var prevPath = Path.ChangeExtension(keyPath, ".prev");
        if (!File.Exists(keyPath)) throw new FileNotFoundException("No identity key to rotate", keyPath);
        var next = FedKey.Create();
        var tmp = keyPath + ".new";
        File.WriteAllText(tmp, Convert.ToBase64String(next.ExportPkcs8()));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Copy(keyPath, prevPath, overwrite: true);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(prevPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, keyPath, overwrite: true);
        return next.ServerId;
    }
}

public static class ResponseSigningExtensions
{
    public static IApplicationBuilder UseResponseSigning(this IApplicationBuilder app) => app.UseMiddleware<ResponseSigningMiddleware>();
}

/// <summary>[2026-11-27 plan §6] Operator CLI for the identity key (never prints the private key).</summary>
public static class IdentityCli
{
    public const string DefaultKey = "Data/federation/identity.key";

    public static int Run(string[] args, string contentRoot, TextWriter o)
    {
        var verb = args.Length > 0 ? args[0] : "";
        var key = DefaultKey;
        for (var i = 1; i < args.Length; i++)
            if (args[i] == "--key" && i + 1 < args.Length) key = args[++i];
            else { o.WriteLine($"Unknown option {args[i]}"); return 64; }
        var path = Path.IsPathRooted(key) ? key : Path.Combine(contentRoot, key);
        try
        {
            switch (verb)
            {
                case "show":
                    if (!File.Exists(path)) throw new FileNotFoundException("no key", path);   // never creates one
                    var s = ResponseSigner.Load(path);
                    o.WriteLine($"serverId {s.ServerId}");
                    o.WriteLine($"spki     {s.PublicB64}");
                    o.WriteLine(File.Exists(Path.ChangeExtension(path, ".prev")) ? "previous key kept (rotation proof is served)" : "no previous key");
                    return 0;
                case "rotate":
                    var id = ResponseSigner.Rotate(path);
                    o.WriteLine($"New identity {id}. The old key is kept as {Path.GetFileName(Path.ChangeExtension(path, ".prev"))}. Restart the server to use it.");
                    return 0;
                default:
                    o.WriteLine("usage: Server-Infinite identity show|rotate [--key PATH]   (default " + DefaultKey + ")");
                    return 64;
            }
        }
        catch (FileNotFoundException) { o.WriteLine($"No identity key at {path}."); return 66; }
    }
}
