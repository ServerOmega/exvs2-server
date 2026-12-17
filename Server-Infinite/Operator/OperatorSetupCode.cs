using System.Security.Cryptography;
using System.Text;

namespace ServerInfinite.Operator;

/// <summary>
/// [2026-12-17 server accounts] One-time code that proves the person finishing first-time setup runs the server: it's
/// printed to the server console/log and written to Data/operator-setup-code.txt (owner-only on Linux/macOS), never
/// returned by any web API. A new code is made at every start while there's no admin; it's deleted once the admin
/// account exists. 12 characters from an alphabet without look-alikes (about 60 bits).
/// </summary>
public sealed class OperatorSetupCode
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private readonly string? _path;
    private readonly object _lock = new();
    private byte[]? _code;

    public OperatorSetupCode(string? path) => _path = path is null ? null : Path.GetFullPath(path);

    public string? FilePath => _path;
    public bool Active { get { lock (_lock) return _code is not null; } }

    /// <summary>Makes a new code (the old one stops working), writes the file and returns the code for the console.</summary>
    public string Generate()
    {
        var chars = new char[12];
        var bytes = RandomNumberGenerator.GetBytes(chars.Length);
        for (var i = 0; i < chars.Length; i++) chars[i] = Alphabet[bytes[i] % Alphabet.Length]; // 256 % 32 == 0: no bias
        var code = new string(chars);
        lock (_lock) _code = Encoding.ASCII.GetBytes(code);
        var shown = $"{code[..4]}-{code[4..8]}-{code[8..]}";
        if (_path is not null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                using var fs = new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.None);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                using var w = new StreamWriter(fs);
                w.WriteLine(shown);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return shown;
    }

    /// <summary>Dashes, spaces and case don't matter. Constant-time compare.</summary>
    public bool Verify(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return false;
        var norm = Encoding.ASCII.GetBytes(new string(input.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray()));
        lock (_lock)
        {
            if (_code is null || norm.Length != _code.Length) return false;
            return CryptographicOperations.FixedTimeEquals(norm, _code);
        }
    }

    /// <summary>After the admin account exists: the code stops working and the file is deleted.</summary>
    public void Clear()
    {
        lock (_lock) _code = null;
        if (_path is not null)
        {
            try { if (File.Exists(_path)) File.Delete(_path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
