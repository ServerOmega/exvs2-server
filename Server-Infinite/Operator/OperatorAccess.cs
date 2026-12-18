using System.Collections.Concurrent;
using System.Net;
using System.Text;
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

    private sealed class Session(string accountId, int passwordVersion, DateTime until)
    {
        public string AccountId { get; } = accountId;
        public int PasswordVersion { get; } = passwordVersion;
        public DateTime Until { get; set; } = until;
        public DateTime CreatedUtc { get; init; }
        public DateTime LastSeenUtc { get; set; }
        public string Ip { get; init; } = "";
    }

    /// <summary>A pending two-factor step: password was right, the code isn't checked yet.</summary>
    private readonly ConcurrentDictionary<string, (string AccountId, DateTime Until, int Tries)> _pendingTotp = new();
    private readonly ConcurrentDictionary<string, string> _pendingTotpSetup = new();

    public sealed record SessionInfo(string Id, string Username, string Role, DateTime CreatedUtc, DateTime LastSeenUtc, DateTime UntilUtc, string Ip, bool Current);

    private static string SessionId(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)))[..16].ToLowerInvariant();

    /// <summary>Sessions of one account (or all, for admins). The id is a hash prefix, never the token.</summary>
    public List<SessionInfo> Sessions(string? accountId, string? currentToken, bool showIps)
    {
        var now = _now();
        var list = new List<SessionInfo>();
        foreach (var kv in _sessions)
        {
            if (kv.Value.Until <= now) { _sessions.TryRemove(kv.Key, out _); continue; }
            if (accountId is not null && kv.Value.AccountId != accountId) continue;
            var a = Accounts.ById(kv.Value.AccountId);
            if (a is null) continue;
            list.Add(new SessionInfo(SessionId(kv.Key), a.Username, a.Role, kv.Value.CreatedUtc, kv.Value.LastSeenUtc, kv.Value.Until,
                showIps ? kv.Value.Ip : "", currentToken is not null && kv.Key == currentToken));
        }
        return list.OrderByDescending(s => s.LastSeenUtc).ToList();
    }

    /// <summary>Ends one session by its id. Only sessions of <paramref name="accountId"/> unless null (admin).</summary>
    public bool EndSession(string id, string? accountId)
    {
        foreach (var kv in _sessions)
            if (SessionId(kv.Key) == id && (accountId is null || kv.Value.AccountId == accountId))
                return _sessions.TryRemove(kv.Key, out _);
        return false;
    }

    /// <summary>Signs an account out everywhere, except <paramref name="keepToken"/> when given.</summary>
    public int EndSessionsOf(string accountId, string? keepToken = null)
    {
        var n = 0;
        foreach (var kv in _sessions)
            if (kv.Value.AccountId == accountId && kv.Key != keepToken && _sessions.TryRemove(kv.Key, out _)) n++;
        return n;
    }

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


    public enum LoginResult { Ok, Wrong, NoAccounts, TooMany, Busy, NeedsCode }

    /// <summary>Password step. When the account has two-factor sign-in on, returns NeedsCode and a pending token instead of a session.</summary>
    public LoginResult Login(IPAddress? remote, string? username, string? password, out string? session, out string? pending) =>
        LoginCore(remote, username, password, out session, out pending);

    public LoginResult Login(IPAddress? remote, string? username, string? password, out string? session) =>
        LoginCore(remote, username, password, out session, out _);

    private LoginResult LoginCore(IPAddress? remote, string? username, string? password, out string? session, out string? pending)
    {
        pending = null;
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
        if (a!.TotpEnabled)
        {
            pending = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            _pendingTotp[pending] = (a.Id, _now().AddMinutes(5), 0);
            return LoginResult.NeedsCode;
        }
        session = NewSession(a!, remote);
        Accounts.NoteSignIn(a.Id);
        return LoginResult.Ok;
    }

    /// <summary>Second step: the 6-digit code from the authenticator app, or a recovery code.</summary>
    public LoginResult LoginCode(IPAddress? remote, string? pending, string? code, out string? session)
    {
        session = null;
        if (string.IsNullOrEmpty(pending) || !_pendingTotp.TryGetValue(pending, out var p) || p.Until <= _now()) return LoginResult.Wrong;
        if (!TakeAttempt(remote)) return LoginResult.TooMany;
        var a = Accounts.ById(p.AccountId);
        var ok = false;
        if (a is not null && !a.Disabled && a.TotpEnabled)
        {
            var c = (code ?? "").Trim();
            if (Totp.Verify(a.TotpSecret, c, _now(), a.TotpLastStep, out var step))
            {
                Accounts.SetTotp(a.Id, x => { x.TotpLastStep = step; return null; });
                ok = true;
            }
            else
            {
                var h = Totp.RecoveryHash(c);
                if (a.RecoveryHashes.Contains(h))
                {
                    Accounts.SetTotp(a.Id, x => { x.RecoveryHashes.Remove(h); return null; });
                    ok = true;
                }
            }
        }
        if (!ok)
        {
            Fail(remote);
            if (p.Tries + 1 >= 5) _pendingTotp.TryRemove(pending, out _); else _pendingTotp[pending] = (p.AccountId, p.Until, p.Tries + 1);
            return LoginResult.Wrong;
        }
        _pendingTotp.TryRemove(pending, out _);
        session = NewSession(a!, remote);
        Accounts.NoteSignIn(a!.Id);
        return LoginResult.Ok;
    }

    /// <summary>Starts two-factor setup: a new secret (shown once, as text and otpauth link). Not on until confirmed with a code.</summary>
    public (string Secret, string Uri) BeginTotpSetup(OperatorAccount a)
    {
        var secret = Totp.NewSecret();
        _pendingTotpSetup[a.Id] = secret;
        return (secret, Totp.Uri(secret, a.Username));
    }

    public (bool Ok, string? Error, List<string> Recovery) ConfirmTotpSetup(OperatorAccount a, string? code)
    {
        if (!_pendingTotpSetup.TryGetValue(a.Id, out var secret)) return (false, "Start the two-factor setup first.", new());
        if (!Totp.Verify(secret, code, _now(), 0, out var step)) return (false, "That code isn't right. Check the app and try the newest code.", new());
        var recovery = Totp.NewRecoveryCodes();
        var r = Accounts.SetTotp(a.Id, x => { x.TotpSecret = secret; x.TotpLastStep = step; x.RecoveryHashes = recovery.Select(Totp.RecoveryHash).ToList(); return null; });
        if (!r.Ok) return (false, r.Error, new());
        _pendingTotpSetup.TryRemove(a.Id, out _);
        return (true, null, recovery);
    }

    public OperatorAccountStore.Result DisableTotp(string accountId) =>
        Accounts.SetTotp(accountId, x => { x.TotpSecret = ""; x.RecoveryHashes = new(); x.TotpLastStep = 0; return null; });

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
    public string NewSession(OperatorAccount a) => NewSession(a, null);

    public string NewSession(OperatorAccount a, IPAddress? remote)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var ip = remote is null ? "" : (remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote).ToString();
        _sessions[token] = new Session(a.Id, a.PasswordVersion, _now().AddHours(Math.Clamp(_cfg.SessionHours, 1, 168))) { CreatedUtc = _now(), LastSeenUtc = _now(), Ip = ip };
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
