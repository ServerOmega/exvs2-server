using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ServerInfinite.Operator;

/// <summary>[2026-12-17 server accounts] One person who manages the server. The password is stored only as a
/// PBKDF2-SHA256 hash with its own salt (<see cref="OperatorPassword"/>).</summary>
public sealed class OperatorAccount
{
    public const string RoleAdmin = "admin";
    public const string RoleOperator = "operator";

    public string Id { get; set; } = "";
    public string Username { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string Role { get; set; } = RoleOperator;
    public List<string> Permissions { get; set; } = new();
    public bool Disabled { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? LastSignInUtc { get; set; }
    /// <summary>Bumped on every password change or reset; sessions made before it end.</summary>
    public int PasswordVersion { get; set; }
    /// <summary>[2026-12-17 2FA] Base32 TOTP secret while two-factor sign-in is on; empty = off. Never returned after setup.</summary>
    public string TotpSecret { get; set; } = "";
    /// <summary>Hashes of unused one-time recovery codes.</summary>
    public List<string> RecoveryHashes { get; set; } = new();
    /// <summary>Last TOTP time step accepted, so a code can't be used twice.</summary>
    public long TotpLastStep { get; set; }

    [JsonIgnore] public bool TotpEnabled => !string.IsNullOrEmpty(TotpSecret);

    [JsonIgnore] public bool IsAdmin => Role == RoleAdmin;

    public OperatorAccount Clone() => new()
    {
        Id = Id, Username = Username, PasswordHash = PasswordHash, Role = Role, Permissions = new List<string>(Permissions),
        Disabled = Disabled, CreatedUtc = CreatedUtc, LastSignInUtc = LastSignInUtc, PasswordVersion = PasswordVersion,
        TotpSecret = TotpSecret, RecoveryHashes = new List<string>(RecoveryHashes), TotpLastStep = TotpLastStep,
    };
}

/// <summary>
/// [2026-12-17 server accounts] The operator accounts file (Data/operator-accounts.json next to the server; Data is
/// kept by auto-update and deploy). Reads are lock-free lookups in an immutable snapshot, so checking a session costs
/// two dictionary lookups. Writes (rare: account changes) take a lock, write a temp file (owner-only on Linux/macOS)
/// and move it over. There is always at least one enabled admin once the first one exists.
/// </summary>
public sealed class OperatorAccountStore
{
    public const int UsernameMin = 3, UsernameMax = 32;
    private static readonly Regex UsernameRx = new("^[A-Za-z0-9._-]+$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string? _path;
    private readonly Func<DateTime> _now;
    private readonly object _write = new();
    private volatile Snapshot _snap = Snapshot.Empty;

    private sealed record Snapshot(IReadOnlyDictionary<string, OperatorAccount> ById, IReadOnlyDictionary<string, OperatorAccount> ByName)
    {
        public static readonly Snapshot Empty = new(new Dictionary<string, OperatorAccount>(), new Dictionary<string, OperatorAccount>(StringComparer.OrdinalIgnoreCase));
    }

    private sealed class FileModel
    {
        public int Version { get; set; } = 1;
        public List<OperatorAccount> Accounts { get; set; } = new();
    }

    /// <param name="path">The accounts file, or null to keep accounts in memory only (tests).</param>
    /// <param name="hashIterations">PBKDF2 iterations for new hashes (tests use fewer).</param>
    public OperatorAccountStore(string? path, Func<DateTime>? now = null, int hashIterations = OperatorPassword.Iterations)
    {
        _path = path is null ? null : Path.GetFullPath(path);
        _now = now ?? (() => DateTime.UtcNow);
        HashIterations = hashIterations;
        if (_path is not null) Load();
    }

    public static OperatorAccountStore InMemory(int hashIterations = 20_000) => new(null, null, hashIterations);

    public int HashIterations { get; }
    public string? FilePath => _path;

    /// <summary>Set when the file existed but couldn't be read; it was renamed to this and setup starts over.</summary>
    public string? UnreadableFileMovedTo { get; private set; }

    public bool HasAny => _snap.ById.Count > 0;
    public int Count => _snap.ById.Count;

    public OperatorAccount? ById(string? id) => id is not null && _snap.ById.TryGetValue(id, out var a) ? a : null;
    public OperatorAccount? ByUsername(string? name) => name is not null && _snap.ByName.TryGetValue(name.Trim(), out var a) ? a : null;

    /// <summary>Accounts as copies, sorted: admins first, then by name.</summary>
    public List<OperatorAccount> List() =>
        _snap.ById.Values.OrderBy(a => a.IsAdmin ? 0 : 1).ThenBy(a => a.Username, StringComparer.OrdinalIgnoreCase).Select(a => a.Clone()).ToList();

    public int EnabledAdmins => _snap.ById.Values.Count(a => a.IsAdmin && !a.Disabled);

    public static string? UsernameProblem(string? name)
    {
        var n = (name ?? "").Trim();
        if (n.Length < UsernameMin || n.Length > UsernameMax) return $"Use {UsernameMin}-{UsernameMax} characters for the username.";
        if (!UsernameRx.IsMatch(n)) return "Use only letters, numbers, dots, dashes and underscores in the username.";
        return null;
    }

    public sealed record Result(bool Ok, string? Error, OperatorAccount? Account = null)
    {
        public static Result Fail(string e) => new(false, e);
    }

    public Result Create(string? username, string? password, string role, IEnumerable<string>? permissions)
    {
        var name = (username ?? "").Trim();
        if (UsernameProblem(name) is { } up) return Result.Fail(up);
        if (OperatorPassword.Problem(password) is { } pp) return Result.Fail(pp);
        if (role is not (OperatorAccount.RoleAdmin or OperatorAccount.RoleOperator)) return Result.Fail("Choose Admin or Operator.");
        var hash = OperatorPassword.Hash(password!, HashIterations); // outside the lock: hashing is the slow part
        lock (_write)
        {
            if (_snap.ByName.ContainsKey(name)) return Result.Fail("That username is taken.");
            var a = new OperatorAccount
            {
                Id = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant(),
                Username = name,
                PasswordHash = hash,
                Role = role,
                Permissions = role == OperatorAccount.RoleAdmin ? new() : OperatorPermissions.Normalize(permissions),
                CreatedUtc = _now(),
            };
            var err = Commit(_snap.ById.Values.Select(x => x.Clone()).Append(a).ToList());
            return err is null ? new Result(true, null, a.Clone()) : Result.Fail(err);
        }
    }

    /// <summary>Change role, permissions and/or disabled. Refuses anything that would leave no enabled admin.</summary>
    public Result Update(string id, string? role, IEnumerable<string>? permissions, bool? disabled)
    {
        if (role is not null and not (OperatorAccount.RoleAdmin or OperatorAccount.RoleOperator)) return Result.Fail("Choose Admin or Operator.");
        lock (_write)
        {
            var list = _snap.ById.Values.Select(x => x.Clone()).ToList();
            var a = list.FirstOrDefault(x => x.Id == id);
            if (a is null) return Result.Fail("That account doesn't exist.");
            if (role is not null) a.Role = role;
            if (disabled is { } d) a.Disabled = d;
            if (a.IsAdmin) a.Permissions = new();
            else if (permissions is not null) a.Permissions = OperatorPermissions.Normalize(permissions);
            if (!list.Any(x => x.IsAdmin && !x.Disabled)) return Result.Fail("There must always be at least one admin who can sign in.");
            var err = Commit(list);
            return err is null ? new Result(true, null, a.Clone()) : Result.Fail(err);
        }
    }

    /// <summary>New password (admin reset or the user's own change). Ends that account's other sessions.</summary>
    public Result SetPassword(string id, string? password)
    {
        if (OperatorPassword.Problem(password) is { } pp) return Result.Fail(pp);
        var hash = OperatorPassword.Hash(password!, HashIterations);
        lock (_write)
        {
            var list = _snap.ById.Values.Select(x => x.Clone()).ToList();
            var a = list.FirstOrDefault(x => x.Id == id);
            if (a is null) return Result.Fail("That account doesn't exist.");
            a.PasswordHash = hash;
            a.PasswordVersion++;
            var err = Commit(list);
            return err is null ? new Result(true, null, a.Clone()) : Result.Fail(err);
        }
    }

    public Result Delete(string id)
    {
        lock (_write)
        {
            var list = _snap.ById.Values.Select(x => x.Clone()).ToList();
            var a = list.FirstOrDefault(x => x.Id == id);
            if (a is null) return Result.Fail("That account doesn't exist.");
            list.Remove(a);
            if (!list.Any(x => x.IsAdmin && !x.Disabled)) return Result.Fail("You can't delete the last admin.");
            var err = Commit(list);
            return err is null ? new Result(true, null, a) : Result.Fail(err);
        }
    }

    /// <summary>Change two-factor settings. Saved to the file.</summary>
    public Result SetTotp(string id, Func<OperatorAccount, string?> change)
    {
        lock (_write)
        {
            var list = _snap.ById.Values.Select(x => x.Clone()).ToList();
            var a = list.FirstOrDefault(x => x.Id == id);
            if (a is null) return Result.Fail("That account doesn't exist.");
            if (change(a) is { } problem) return Result.Fail(problem);
            var err = Commit(list);
            return err is null ? new Result(true, null, a.Clone()) : Result.Fail(err);
        }
    }

    /// <summary>Remembered in memory (saved with the next account change), so signing in never writes the file.</summary>
    public void NoteSignIn(string id)
    {
        if (_snap.ById.TryGetValue(id, out var a)) a.LastSignInUtc = _now();
    }

    private string? Commit(List<OperatorAccount> list)
    {
        if (_path is not null)
        {
            try { WriteFile(list); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "Couldn't save the accounts file: " + ex.Message; }
        }
        _snap = Build(list);
        return null;
    }

    private static Snapshot Build(IEnumerable<OperatorAccount> list)
    {
        var byId = new Dictionary<string, OperatorAccount>();
        var byName = new Dictionary<string, OperatorAccount>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in list)
        {
            if (string.IsNullOrEmpty(a.Id) || string.IsNullOrEmpty(a.Username) || byId.ContainsKey(a.Id) || byName.ContainsKey(a.Username)) continue;
            a.Permissions = a.IsAdmin ? new() : OperatorPermissions.Normalize(a.Permissions);
            byId[a.Id] = a;
            byName[a.Username] = a;
        }
        return new Snapshot(byId, byName);
    }

    private void Load()
    {
        if (!File.Exists(_path)) return;
        try
        {
            var model = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(_path!)) ?? throw new JsonException("empty");
            _snap = Build(model.Accounts.Where(a => a.Role is OperatorAccount.RoleAdmin or OperatorAccount.RoleOperator));
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // Never guess: set it aside so first-time setup (setup code) can make a new admin.
            var moved = _path + ".unreadable-" + _now().ToString("yyyyMMdd-HHmmss");
            try { File.Move(_path!, moved); UnreadableFileMovedTo = moved; } catch (IOException) { }
            _snap = Snapshot.Empty;
        }
    }

    private void WriteFile(List<OperatorAccount> list)
    {
        var dir = Path.GetDirectoryName(_path!)!;
        Directory.CreateDirectory(dir);
        var tmp = _path + ".tmp";
        var json = JsonSerializer.Serialize(new FileModel { Accounts = list }, Json);
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            using var w = new StreamWriter(fs);
            w.Write(json);
        }
        File.Move(tmp, _path!, overwrite: true);
    }
}
