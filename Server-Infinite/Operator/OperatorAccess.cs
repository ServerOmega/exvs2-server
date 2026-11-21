using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Operator;

/// <summary>
/// Who is the server operator: a browser on this PC (loopback, when <see cref="WebSetupConfigurations.LoopbackIsOperator"/>),
/// or anyone who signed in with the operator password (session token in header X-Operator-Session). A card's access
/// code never makes anyone an operator, and an operator session never grants card edits.
/// </summary>
public sealed class OperatorAccess
{
    public const string SessionHeader = "X-Operator-Session";
    private readonly WebSetupConfigurations _cfg;
    private readonly Func<DateTime> _now;
    private readonly ConcurrentDictionary<string, DateTime> _sessions = new();
    private readonly ConcurrentDictionary<string, Queue<DateTime>> _fails = new();
    public const int MaxFailuresPerMinute = 5;

    public OperatorAccess(IOptions<CardServerConfig> options, Func<DateTime>? now = null)
    {
        _cfg = options.Value.WebSetup;
        _now = now ?? (() => DateTime.UtcNow);
    }

    public bool PasswordSet => !string.IsNullOrEmpty(_cfg.OperatorPasswordHash);

    public bool IsLoopbackOperator(IPAddress? remote) =>
        _cfg.LoopbackIsOperator && remote is not null && IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote);

    public bool IsOperator(IPAddress? remote, string? session) => IsLoopbackOperator(remote) || HasSession(session);

    public bool HasSession(string? session)
    {
        if (string.IsNullOrEmpty(session) || !PasswordSet) return false;
        if (!_sessions.TryGetValue(session, out var until)) return false;
        if (until > _now()) return true;
        _sessions.TryRemove(session, out _);
        return false;
    }

    public enum LoginResult { Ok, Wrong, NoPassword, TooMany }

    public LoginResult Login(IPAddress? remote, string? password, out string? session)
    {
        session = null;
        if (!PasswordSet) return LoginResult.NoPassword;
        var key = remote?.ToString() ?? "?";
        var q = _fails.GetOrAdd(key, _ => new Queue<DateTime>());
        lock (q)
        {
            while (q.Count > 0 && _now() - q.Peek() > TimeSpan.FromMinutes(1)) q.Dequeue();
            if (q.Count >= MaxFailuresPerMinute) return LoginResult.TooMany;
            if (!OperatorPassword.Verify(password, _cfg.OperatorPasswordHash)) { q.Enqueue(_now()); return LoginResult.Wrong; }
        }
        session = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _sessions[session] = _now().AddHours(Math.Clamp(_cfg.SessionHours, 1, 168));
        return LoginResult.Ok;
    }

    public void Logout(string? session) { if (session is not null) _sessions.TryRemove(session, out _); }

    /// <summary>After a password change or removal every password session ends.</summary>
    public void EndAllSessions() => _sessions.Clear();

    public int SessionCount => _sessions.Count;
}
