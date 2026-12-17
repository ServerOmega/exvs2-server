using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Operator;

/// <summary>Who is making an operator request and what they may do.</summary>
public sealed record OperatorPrincipal(string? AccountId, string Username, bool IsAdmin, IReadOnlyCollection<string> Permissions, bool FromThisPc)
{
    public bool Can(string permission) => IsAdmin || Permissions.Contains(permission);
}

/// <summary>
/// Who may manage the server. [2026-12-17 server accounts] People sign in with a username and password (admin = full
/// access including accounts; operator = only the permissions an admin ticked, see <see cref="OperatorPermissions"/>).
/// The session token goes in header X-Operator-Session. A browser on this PC (loopback, when
/// <see cref="WebSetupConfigurations.LoopbackIsOperator"/>) counts as an admin, but only after the first admin account
/// exists. Until then nobody is an operator: the only thing anyone can do is create the first admin, with the one-time
/// setup code from the server console (or, on a server upgraded from the single operator password, that old password).
/// A card's access code never makes anyone an operator, and an operator session never grants card edits.
/// Checks are in-memory lookups (no I/O); password hashing only happens on sign-in, rate-limited and capped.
/// </summary>
public sealed class OperatorAccess
{
    public const string SessionHeader = "X-Operator-Session";
    public const int MaxFailuresPerMinute = 5;
    /// <summary>Wrong passwords for one username (from any address) before it's locked for <see cref="LockoutMinutes"/>.</summary>
    public const int MaxFailuresPerUser = 10;
    public const int LockoutMinutes = 15;
    /// <summary>Password checks running at once; more get "busy" instead of queueing CPU work.</summary>
    public const int MaxConcurrentHashes = 2;

    private readonly WebSetupConfigurations _cfg;
    private readonly Func<DateTime> _now;
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly ConcurrentDictionary<string, Queue<DateTime>> _fails = new();
    private readonly ConcurrentDictionary<string, Queue<DateTime>> _userFails = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _hashSlots = new(MaxConcurrentHashes, MaxConcurrentHashes);
    private readonly Lazy<string> _dummyHash;

    private sealed record Session(string AccountId, int PasswordVersion, DateTime Until);

    public OperatorAccess(IOptions<CardServerConfig> options, Func<DateTime>? now = null, OperatorAccountStore? accounts = null, OperatorSetupCode? setupCode = null)
    {
        _cfg = options.Value.WebSetup;
        _now = now ?? (() => DateTime.UtcNow);
        Accounts = accounts ?? OperatorAccountStore.InMemory();
        SetupCode = setupCode ?? new OperatorSetupCode(null);
        _dummyHash = new Lazy<string>(() => OperatorPassword.Hash(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), Accounts.HashIterations));
    }

    public OperatorAccountStore Accounts { get; }
    public OperatorSetupCode SetupCode { get; }

    public bool AccountsExist => Accounts.HasAny;
    /// <summary>No account yet: the web UI shows only "create the admin account".</summary>
    public bool NeedsFirstAdmin => !Accounts.HasAny;
    /// <summary>Upgraded server: the old single operator password still works, once, to create the admin account.</summary>
    public bool LegacyPasswordSet => !Accounts.HasAny && !string.IsNullOrEmpty(_cfg.OperatorPasswordHash);
    /// <summary>Signing in with a password is possible (kept for the old status field).</summary>
    public bool PasswordSet => Accounts.HasAny;

    public static bool IsLoopbackAddress(IPAddress? remote) =>
        remote is not null && IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote);

    /// <summary>[2026-12-17 sign-in everywhere] Always false: a browser on the server PC never gets operator access
    /// without signing in, whatever WebSetup.LoopbackIsOperator says (that setting is retired).</summary>
    public bool IsLoopbackOperator(IPAddress? remote) => false;

    /// <summary>The request came from the PC running the server. This grants nothing; it only decides whether details
    /// limited to the server PC (program paths, key file path) are shown to a signed-in operator.</summary>
    public static bool FromServerPc(IPAddress? remote) => IsLoopbackAddress(remote);

    public OperatorPrincipal? Resolve(IPAddress? remote, string? session)
    {
        var acct = SessionAccount(session);
        // Sign-in everywhere: only a session counts, from anywhere, the server PC included.
        if (acct is null) return null;
        return new OperatorPrincipal(acct.Id, acct.Username, acct.IsAdmin, acct.Permissions, false);
    }

    public OperatorPrincipal? Resolve(HttpContext ctx) =>
        Resolve(ctx.Connection.RemoteIpAddress, ctx.Request.Headers[SessionHeader].FirstOrDefault());

    public bool IsOperator(IPAddress? remote, string? session) => Resolve(remote, session) is not null;

    public bool Can(IPAddress? remote, string? session, string permission) => Resolve(remote, session)?.Can(permission) == true;
    public bool Can(HttpContext ctx, string permission) => Resolve(ctx)?.Can(permission) == true;
    public bool IsAdmin(HttpContext ctx) => Resolve(ctx)?.IsAdmin == true;

    /// <summary>The one-line reason shown when a request isn't allowed.</summary>
    public string DeniedMessage(HttpContext ctx) => DeniedMessage(Resolve(ctx));

    public string DeniedMessage(OperatorPrincipal? p) =>
        NeedsFirstAdmin ? "Create the admin account first: open the Setup page."
        : p is null ? "Sign in with your operator account."
        : "Your account isn't allowed to do this. Ask an admin.";

    public bool HasSession(string? session) => SessionAccount(session) is not null;

    private OperatorAccount? SessionAccount(string? session)
    {
        if (string.IsNullOrEmpty(session) || !_sessions.TryGetValue(session, out var s)) return null;
        var a = Accounts.ById(s.AccountId);
        if (a is null || a.Disabled || a.PasswordVersion != s.PasswordVersion || s.Until <= _now())
        {
            _sessions.TryRemove(session, out _);
            return null;
        }
        return a;
    }

    public enum LoginResult { Ok, Wrong, NoAccounts, TooMany, Busy }

    public LoginResult Login(IPAddress? remote, string? username, string? password, out string? session)
    {
        session = null;
        if (!Accounts.HasAny) return LoginResult.NoAccounts;
        var name = (username ?? "").Trim();
        if (!TakeAttempt(remote) || UserLocked(name)) return LoginResult.TooMany;
        if (!_hashSlots.Wait(0)) return LoginResult.Busy;
        bool ok;
        var a = Accounts.ByUsername(name);
        try
        {
            // Unknown names cost the same as known ones, so timing doesn't reveal which usernames exist.
            ok = OperatorPassword.Verify(password, a?.PasswordHash ?? _dummyHash.Value) && a is not null && !a.Disabled;
        }
        finally { _hashSlots.Release(); }
        if (!ok)
        {
            Fail(remote);
            if (name.Length > 0) FailUser(name);
            return LoginResult.Wrong;
        }
        _userFails.TryRemove(name, out _);
        session = NewSession(a!);
        Accounts.NoteSignIn(a!.Id);
        return LoginResult.Ok;
    }

    public enum FirstAdminResult { Ok, AlreadyDone, WrongCode, TooMany, Invalid }

    /// <summary>
    /// Creates the first admin account. Proof that you run the server: the setup code from the console/file, or the old
    /// operator password on a server upgraded from it. On success the setup code is cleared and the new admin is signed in.
    /// </summary>
    public FirstAdminResult CreateFirstAdmin(IPAddress? remote, string? setupCode, string? legacyPassword, string? username,
        string? password, out string? session, out string? error)
    {
        session = null; error = null;
        if (Accounts.HasAny) { error = "The admin account already exists. Sign in instead."; return FirstAdminResult.AlreadyDone; }
        if (!TakeAttempt(remote)) { error = "Too many tries. Wait a minute."; return FirstAdminResult.TooMany; }
        var proof = SetupCode.Verify(setupCode) || (!string.IsNullOrEmpty(legacyPassword) && LegacyPasswordSet && VerifyLegacy(legacyPassword));
        if (!proof)
        {
            Fail(remote);
            error = LegacyPasswordSet ? "That setup code or old operator password isn't right." : "That setup code isn't right. Check the server console or Data/operator-setup-code.txt.";
            return FirstAdminResult.WrongCode;
        }
        var res = Accounts.Create(username, password, OperatorAccount.RoleAdmin, null);
        if (!res.Ok)
        {
            error = Accounts.HasAny ? "The admin account already exists. Sign in instead." : res.Error;
            return Accounts.HasAny ? FirstAdminResult.AlreadyDone : FirstAdminResult.Invalid;
        }
        SetupCode.Clear();
        session = NewSession(res.Account!);
        Accounts.NoteSignIn(res.Account!.Id);
        return FirstAdminResult.Ok;
    }

    private bool VerifyLegacy(string password)
    {
        if (!_hashSlots.Wait(0)) return false;
        try { return OperatorPassword.Verify(password, _cfg.OperatorPasswordHash); }
        finally { _hashSlots.Release(); }
    }

    /// <summary>Checks the signed-in account's current password (for "change my password").</summary>
    public bool VerifyPassword(OperatorAccount a, string? password, IPAddress? remote)
    {
        if (!TakeAttempt(remote) || !_hashSlots.Wait(0)) return false;
        bool ok;
        try { ok = OperatorPassword.Verify(password, a.PasswordHash); }
        finally { _hashSlots.Release(); }
        if (!ok) Fail(remote);
        return ok;
    }

    /// <summary>A fresh session for an account (after it changed its own password, the old ones end).</summary>
    public string NewSession(OperatorAccount a)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _sessions[token] = new Session(a.Id, a.PasswordVersion, _now().AddHours(Math.Clamp(_cfg.SessionHours, 1, 168)));
        return token;
    }

    public void Logout(string? session) { if (session is not null) _sessions.TryRemove(session, out _); }

    public void EndAllSessions() => _sessions.Clear();

    /// <summary>Removes expired sessions (they're also dropped when used).</summary>
    public int SessionCount
    {
        get
        {
            var now = _now();
            foreach (var kv in _sessions) if (kv.Value.Until <= now) _sessions.TryRemove(kv.Key, out _);
            return _sessions.Count;
        }
    }

    private bool TakeAttempt(IPAddress? remote)
    {
        var q = _fails.GetOrAdd(remote?.ToString() ?? "?", _ => new Queue<DateTime>());
        lock (q)
        {
            while (q.Count > 0 && _now() - q.Peek() > TimeSpan.FromMinutes(1)) q.Dequeue();
            return q.Count < MaxFailuresPerMinute;
        }
    }

    private void Fail(IPAddress? remote)
    {
        var q = _fails.GetOrAdd(remote?.ToString() ?? "?", _ => new Queue<DateTime>());
        lock (q) q.Enqueue(_now());
    }

    private bool UserLocked(string name)
    {
        if (name.Length == 0 || !_userFails.TryGetValue(name, out var q)) return false;
        lock (q)
        {
            while (q.Count > 0 && _now() - q.Peek() > TimeSpan.FromMinutes(LockoutMinutes)) q.Dequeue();
            return q.Count >= MaxFailuresPerUser;
        }
    }

    private void FailUser(string name)
    {
        // Only real usernames count, so made-up names can't grow this map.
        if (Accounts.ByUsername(name) is null) return;
        var q = _userFails.GetOrAdd(name, _ => new Queue<DateTime>());
        lock (q) q.Enqueue(_now());
    }
}
