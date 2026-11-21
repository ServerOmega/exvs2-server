using MediatR;
using Microsoft.Extensions.Options;
using nue.protocol.exvs;
using ServerInfinite.Models.Config;
using ServerInfinite.Persistence;

namespace ServerInfinite.Handlers.Game;

public record RegisterPcbCommand(Request Request, string BaseAddress) : IRequest<Response>;

public class RegisterPcbCommandHandler : IRequestHandler<RegisterPcbCommand, Response>
{
    private readonly CardServerConfig _config;
    private readonly ServerDbContext _context;
    private readonly ILogger<RegisterPcbCommandHandler>? _logger;
    private readonly IHttpContextAccessor? _http;
    
    public RegisterPcbCommandHandler(IOptions<CardServerConfig> options, ServerDbContext context,
        ILogger<RegisterPcbCommandHandler>? logger = null, IHttpContextAccessor? http = null)
    {
        _config = options.Value;
        _context = context;
        _logger = logger;
        _http = http;
    }
    
    public Task<Response> Handle(RegisterPcbCommand command, CancellationToken cancellationToken)
    {
        var request = command.Request;
        
        var response = new Response
        {
            Type = request.Type,
            RequestId = request.RequestId,
            Error = Error.Success,
            register_pcb = new Response.RegisterPcb
            {
                NextMaintenanceStartAt = 2005364002,
                NextMaintenanceEndAt = 2005364004,
                SramClear = true,
                // LmIpAddresses = {"192.168.50.239"},
                Ipv4Flag = true,
                ServerInfoes =
                {
                    new Response.RegisterPcb.ServerInfo
                    {
                        ServerType = ServerType.SrvMatch,
                        Uri = $"{command.BaseAddress}/match",
                        Port = 12345
                    }
                }
            }
        };

        AddOnlineMatchingServers(response.register_pcb, command.BaseAddress);

        return Task.FromResult(response);
    }

    /// <summary>
    /// exvs2-lobbies / EXPERIMENTAL (untested with the real game):
    /// the cabinet uses the SRV_MATCH uri verbatim as the full MMS URL (port ignored) and only starts
    /// online matching (STUN + IssueNodeId) when an SRV_STUN entry is present.
    /// </summary>
    private void AddOnlineMatchingServers(Response.RegisterPcb registerPcb, string baseAddress)
    {
        var mm = _config.OnlineMatching;
        if (!mm.Enabled)
        {
            return;
        }

        var matchUrl = string.IsNullOrWhiteSpace(mm.MatchUrl) ? $"http://{baseAddress}/match" : mm.MatchUrl.Trim();
        var stunHost = string.IsNullOrWhiteSpace(mm.StunHost) ? HostOnly(baseAddress) : mm.StunHost.Trim();

        registerPcb.ServerInfoes.Clear();
        registerPcb.ServerInfoes.Add(new Response.RegisterPcb.ServerInfo
        {
            ServerType = ServerType.SrvMatch,
            Uri = matchUrl,
            Port = 0
        });
        var stun = new Response.RegisterPcb.ServerInfo
        {
            ServerType = ServerType.SrvStun,
            Uri = stunHost,
            Port = mm.StunPort
        };
        if (!string.IsNullOrEmpty(mm.StunUser))
        {
            stun.AccountName = mm.StunUser;
            stun.AccountPass = mm.StunPass;
        }
        registerPcb.ServerInfoes.Add(stun);

        // exvs2-lobbies: one line per RegisterPcb with what this cabinet was told (addresses only, no serial)
        var src = _http?.HttpContext?.Connection.RemoteIpAddress;
        if (src is { IsIPv4MappedToIPv6: true }) src = src.MapToIPv4();
        var srcText = src?.ToString() ?? "-";
        _logger?.LogInformation("NET register-pcb src={Source} -> match={Match} stun={Stun}:{Port}",
            srcText, matchUrl, stunHost, mm.StunPort);
        if (src != null && !System.Net.IPAddress.IsLoopback(src) &&
            (IsLoopbackHost(stunHost) || IsLoopbackHost(HostOfUrl(matchUrl))))
            _logger?.LogWarning("NET-WARN register-pcb src={Source}: a remote cabinet was given a loopback " +
                                "match/STUN address ({Match}, {Stun}) - set MatchUrl/StunHost to an address it can reach",
                srcText, matchUrl, stunHost);
    }

    private static bool IsLoopbackHost(string host) =>
        host is "localhost" or "::1" || host.StartsWith("127.");

    private static string HostOfUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host.Trim('[', ']') : "";

    private static string HostOnly(string baseAddress)
    {
        // "1.2.3.4:28080" -> "1.2.3.4", "[::1]:28080" -> "::1"
        if (baseAddress.StartsWith('['))
        {
            var end = baseAddress.IndexOf(']');
            return end > 0 ? baseAddress[1..end] : baseAddress;
        }
        var colon = baseAddress.LastIndexOf(':');
        return colon > 0 ? baseAddress[..colon] : baseAddress;
    }
}