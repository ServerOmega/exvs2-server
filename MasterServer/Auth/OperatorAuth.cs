using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Exvs2.Master.Auth;

/// <summary>
/// Who may use the operator page: a browser on the master's own machine (LoopbackIsOperator, not via a proxy) or a
/// session from the operator password ({DataDir}/operator.json, PBKDF2-SHA256; set with "set-password").
/// Sessions are random tokens in an HttpOnly, SameSite=Strict cookie, kept in memory.
/// </summary>
public sealed class OperatorAuth
{
    public const string Cookie = "exvs2_master_op";
    public const string CsrfHeader = "X-Master-Operator";
    private const int Iterations = 210_000;

    private sealed class PasswordFile
    {
        [JsonPropertyName("passwordHash")] public string PasswordHash { get; set; } = "";
    }

    private readonly IOptionsMonitor<MasterOptions> _opt;
    private readonly IClock _clock;
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTime> _sessions = new(StringComparer.Ordinal);

    public OperatorAuth(IOptionsMonitor<MasterOptions> opt, IClock clock)
    {
        _opt = opt;
        _clock = clock;
    }

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var dk = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(dk)}";
    }

    public static bool Check(string password, string hash)
    {
        var p = (hash ?? "").Split('$');
        if (p.Length != 4 || p[0] != "pbkdf2-sha256" || !int.TryParse(p[1], out var it) || it < 10_000) return false;
        try
        {
            var salt = Convert.FromBase64String(p[2]);
            var want = Convert.FromBase64String(p[3]);
            var dk = Rfc2898DeriveBytes.Pbkdf2(password ?? "", salt, it, HashAlgorithmName.SHA256, want.Length);
            return CryptographicOperations.FixedTimeEquals(dk, want);
        }
        catch (FormatException) { return false; }
    }

    public static void SetPassword(string path, string password)
    {
        if (password.Length < 10) throw new ArgumentException("Use at least 10 characters.");
        SecureFile.Write(path, JsonSerializer.Serialize(new PasswordFile { PasswordHash = Hash(password) }));
    }

    private string StoredHash()
    {
        try
        {
            var path = _opt.CurrentValue.OperatorPath;
            return File.Exists(path) ? JsonSerializer.Deserialize<PasswordFile>(File.ReadAllText(path))?.PasswordHash ?? "" : "";
        }
        catch (Exception ex) when (ex is IOException or JsonException) { return ""; }
    }

    public bool PasswordSet => StoredHash().Length > 0;

    public bool IsLoopback(HttpContext h) =>
        _opt.CurrentValue.LoopbackIsOperator && h.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip)
        && !h.Request.Headers.ContainsKey("X-Forwarded-For") && !h.Request.Headers.ContainsKey("Forwarded");

    public bool IsOperator(HttpContext h)
    {
        if (IsLoopback(h)) return true;
        return SignedIn(h);
    }

    /// <summary>The operator web UI. A password session is required. Being on this machine is not enough.</summary>
    public bool SignedIn(HttpContext h)
    {
        var tok = h.Request.Cookies[Cookie];
        if (string.IsNullOrEmpty(tok) || !PasswordSet) return false;
        lock (_gate) return _sessions.TryGetValue(tok, out var exp) && exp > _clock.UtcNow;
    }

    public string? Login(string? password)
    {
        var hash = StoredHash();
        if (hash.Length == 0 || !Check(password ?? "", hash)) return null;
        var tok = Protocol.MasterSigning.Base64Url(RandomNumberGenerator.GetBytes(32));
        var now = _clock.UtcNow;
        lock (_gate)
        {
            foreach (var k in _sessions.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList()) _sessions.Remove(k);
            _sessions[tok] = now.AddHours(Math.Clamp(_opt.CurrentValue.SessionHours, 1, 168));
        }
        return tok;
    }

    public void Logout(string? tok)
    {
        if (string.IsNullOrEmpty(tok)) return;
        lock (_gate) _sessions.Remove(tok);
    }
}
