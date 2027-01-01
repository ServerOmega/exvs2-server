using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using ServerInfinite.Lobbies;

namespace ServerInfinite.Operator;

public sealed class SecuritySettings
{
    /// <summary>Addresses or ranges (CIDR) that may open the operator pages and API. Empty = anywhere.</summary>
    public List<string> OperatorAllowlist { get; set; } = new();
    /// <summary>Discord webhook URL for alerts. Write-only in the web UI.</summary>
    public string DiscordWebhook { get; set; } = "";
    public bool AlertUpdateAvailable { get; set; } = true;
    public bool AlertErrorSpike { get; set; } = true;
    public bool AlertPeerDropped { get; set; } = true;
    public bool AlertRestart { get; set; } = true;
    /// <summary>Errors in 10 minutes that count as a spike.</summary>
    public int ErrorSpikeThreshold { get; set; } = 20;
}

/// <summary>
/// [2026-12-17 security] Operator security settings in Data/operator-security.json (0600): the operator-page address
/// allowlist and Discord alerts. The allowlist is parsed once and cached; a request check is a short loop over a few
/// ranges and only runs for operator paths.
/// </summary>
public sealed class OperatorSecuritySettings
{
    private readonly string? _path;
    private readonly object _gate = new();
    private SecuritySettings _s = new();
    private (IPAddress Net, int Prefix)[] _ranges = Array.Empty<(IPAddress, int)>();

    public OperatorSecuritySettings(string? path)
    {
        _path = path;
        if (path is not null && File.Exists(path))
        {
            try { _s = JsonSerializer.Deserialize<SecuritySettings>(File.ReadAllText(path)) ?? new(); } catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        }
        _ranges = Parse(_s.OperatorAllowlist);
    }

    public SecuritySettings Get() { lock (_gate) return JsonSerializer.Deserialize<SecuritySettings>(JsonSerializer.Serialize(_s))!; }

    public bool AllowlistActive => _ranges.Length > 0;

    /// <summary>Allowed if the allowlist is empty, the caller is on the server PC, or the address is listed.</summary>
    public bool IsAllowed(IPAddress? remote)
    {
        var ranges = _ranges;
        if (ranges.Length == 0) return true;
        if (remote is null) return false;
        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        if (IPAddress.IsLoopback(remote)) return true;
        foreach (var (net, prefix) in ranges)
            if (net.AddressFamily == remote.AddressFamily && InRange(net, remote, prefix)) return true;
        return false;
    }

    private static bool InRange(IPAddress net, IPAddress ip, int prefix)
    {
        var a = net.GetAddressBytes(); var b = ip.GetAddressBytes();
        for (var i = 0; i < a.Length && prefix > 0; i++, prefix -= 8)
        {
            var mask = prefix >= 8 ? 0xFF : (0xFF << (8 - prefix)) & 0xFF;
            if ((a[i] & mask) != (b[i] & mask)) return false;
        }
        return true;
    }

    public static string? CheckEntry(string entry)
    {
        var e = entry.Trim();
        var parts = e.Split('/');
        if (!IPAddress.TryParse(parts[0], out var ip)) return $"\"{e}\" isn't an IP address or range.";
        var max = ip.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32;
        if (parts.Length > 2 || (parts.Length == 2 && (!int.TryParse(parts[1], out var p) || p < 0 || p > max))) return $"\"{e}\" has a bad range size.";
        return null;
    }

    private static (IPAddress, int)[] Parse(IEnumerable<string> list) =>
        list.Where(e => CheckEntry(e) is null).Select(e =>
        {
            var parts = e.Trim().Split('/');
            var ip = IPAddress.Parse(parts[0]);
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            var max = ip.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32;
            return (ip, parts.Length == 2 ? int.Parse(parts[1]) : max);
        }).ToArray();

    /// <summary>Saves. <paramref name="caller"/> must stay allowed, so an admin can't lock themselves out.</summary>
    public string? Save(SecuritySettings s, IPAddress? caller)
    {
        var list = (s.OperatorAllowlist ?? new()).Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).Distinct().ToList();
        if (list.Count > 100) return "At most 100 addresses.";
        foreach (var e in list) if (CheckEntry(e) is { } p) return p;
        var hook = (s.DiscordWebhook ?? "").Trim();
        if (hook.Length > 0 && hook != "(keep)" && !(Uri.TryCreate(hook, UriKind.Absolute, out var u) && u.Scheme == "https" &&
            (u.Host.Equals("discord.com", StringComparison.OrdinalIgnoreCase) || u.Host.Equals("discordapp.com", StringComparison.OrdinalIgnoreCase) ||
             u.Host.EndsWith(".discord.com", StringComparison.OrdinalIgnoreCase)) && u.AbsolutePath.StartsWith("/api/webhooks/")))
            return "That doesn't look like a Discord webhook URL (https://discord.com/api/webhooks/...).";
        if (s.ErrorSpikeThreshold is < 1 or > 10000) return "The error spike threshold must be 1-10000.";
        var ranges = Parse(list);
        if (ranges.Length > 0 && caller is not null)
        {
            var c = caller.IsIPv4MappedToIPv6 ? caller.MapToIPv4() : caller;
            if (!IPAddress.IsLoopback(c) && !ranges.Any(r => r.Item1.AddressFamily == c.AddressFamily && InRange(r.Item1, c, r.Item2)))
                return "That list doesn't include your own address, so you would lock yourself out.";
        }
        lock (_gate)
        {
            if (hook == "(keep)") hook = _s.DiscordWebhook;
            _s = new SecuritySettings
            {
                OperatorAllowlist = list, DiscordWebhook = hook, AlertUpdateAvailable = s.AlertUpdateAvailable, AlertErrorSpike = s.AlertErrorSpike,
                AlertPeerDropped = s.AlertPeerDropped, AlertRestart = s.AlertRestart, ErrorSpikeThreshold = s.ErrorSpikeThreshold,
            };
            _ranges = ranges;
            Write();
        }
        return null;
    }

    public void ClearWebhook() { lock (_gate) { _s.DiscordWebhook = ""; Write(); } }

    private void Write()
    {
        if (_path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_s, new JsonSerializerOptions { WriteIndented = true }));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tmp, _path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>[2026-12-17 security] Blocks operator pages and APIs from addresses outside the allowlist (when one is set).</summary>
public sealed class OperatorAllowlistMiddleware(RequestDelegate next, OperatorSecuritySettings security,
    Microsoft.Extensions.Options.IOptions<ServerInfinite.Models.Config.CardServerConfig> options)
{
    public async Task InvokeAsync(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value ?? "";
        var open = ServerInfinite.Lobbies.NetworkAccess.ParseMode(options.Value.Security.AccessMode) == ServerInfinite.Lobbies.AccessMode.Open;
        var remote = ctx.Connection.RemoteIpAddress;
        var blocked = IsOperatorPath(path) && (
            (security.AllowlistActive && !security.IsAllowed(remote)) ||
            (open && !security.AllowlistActive && !ServerInfinite.Lobbies.NetworkAccess.IsLoopback(remote)));
        if (blocked)
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            if (path.StartsWith("/ui/", StringComparison.OrdinalIgnoreCase))
                await ctx.Response.WriteAsJsonAsync(new { success = false, status = "NotAllowed", messages = new[] { "Operator pages aren't available from this address." } });
            else
                await ctx.Response.WriteAsync("Operator pages aren't available from this address.");
            return;
        }
        await next(ctx);
    }

    public static bool IsOperatorPath(string path) =>
        path.StartsWith("/ui/operator", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/setup", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/operator", StringComparison.OrdinalIgnoreCase)
        || (path.StartsWith("/moderation", StringComparison.OrdinalIgnoreCase) && !ServerInfinite.Lobbies.NetworkAccess.IsModerationCheckPath(path));
}
