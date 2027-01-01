// Decides whether a cabinet or a card is timed out or banned, and the sentence the Client shows.
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Exvs2.Master.Protocol;
using Microsoft.EntityFrameworkCore;
using nue.protocol.exvs;
using ServerInfinite.Persistence;

namespace ServerInfinite.Moderation;

public sealed class ModerationGate
{
    private readonly BanLog _log;
    private readonly IServiceScopeFactory _scopes;

    public ModerationGate(BanLog log, IServiceScopeFactory scopes)
    {
        _log = log;
        _scopes = scopes;
    }

    public BanLog Log => _log;

    /// <summary>Match entry / check. <paramref name="amIds"/> are the cabinet's pilot ids. A local card's access code is added when this server has it.</summary>
    public BanNotice? ForMatch(string? sourceIp, string? claimedGlobalIp, IEnumerable<uint>? amIds)
    {
        var subjects = new List<(string, string)>();
        AddIp(subjects, sourceIp);
        AddIp(subjects, claimedGlobalIp);
        var ids = (amIds ?? Array.Empty<uint>()).Where(id => id > 0).Distinct().Take(8).ToArray();
        foreach (var id in ids) subjects.Add(("card", "pilot:" + id.ToString(CultureInfo.InvariantCulture)));
        if (ids.Length > 0)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetService<ServerDbContext>();
                if (db is not null)
                    foreach (var id in ids)
                        if (AccessCode(db, id) is { Length: > 0 } code) AddCard(subjects, code);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // a missing database must not turn a match request into a crash
            }
        }
        return _log.Hit(DateTimeOffset.UtcNow, subjects);
    }

    /// <summary>Card swipe and the calls that follow it. An IP ban blocks the cabinet before a card is read.</summary>
    public BanNotice? ForGame(nue.protocol.exvs.Request request, string? sourceIp, ServerDbContext? db)
    {
        var subjects = new List<(string, string)>();
        AddIp(subjects, sourceIp);
        if (request.pre_load_card?.AccessCode is { Length: > 0 } pre) AddCard(subjects, pre);
        if (request.register_card?.AccessCode is { Length: > 0 } reg) AddCard(subjects, reg);
        if (request.load_card is { } load)
        {
            if (load.PilotId > 0) subjects.Add(("card", "pilot:" + load.PilotId.ToString(CultureInfo.InvariantCulture)));
            AddSession(subjects, db, load.SessionId);
        }
        AddSession(subjects, db, request.save_vsm_result?.SessionId);
        AddSession(subjects, db, request.save_vsm_on_result?.SessionId);
        AddSession(subjects, db, request.save_vsc_result?.SessionId);
        AddSession(subjects, db, request.save_vst_result?.SessionId);
        AddSession(subjects, db, request.save_practice_result?.SessionId);
        AddSession(subjects, db, request.save_stage_result?.SessionId);
        AddSession(subjects, db, request.save_battle_log?.SessionId);
        AddSession(subjects, db, request.save_battle_log_on?.SessionId);
        AddSession(subjects, db, request.save_user_play_research_data?.SessionId);
        AddSession(subjects, db, request.save_result_capture?.SessionId);
        return _log.Hit(DateTimeOffset.UtcNow, subjects);
    }

    private static void AddSession(List<(string, string)> subjects, ServerDbContext? db, string? sessionId)
    {
        if (db is null || string.IsNullOrEmpty(sessionId)) return;
        var code = db.CardProfiles.AsNoTracking().Where(x => x.SessionId == sessionId).Select(x => x.AccessCode).FirstOrDefault();
        if (!string.IsNullOrEmpty(code)) AddCard(subjects, code);
    }

    /// <summary>POST /moderation/v1/check. The connection address is always checked. Access code and pilot id are optional.</summary>
    public BanNotice? ForCheck(string? sourceIp, string? accessCode, uint pilotId)
    {
        var subjects = new List<(string, string)>();
        AddIp(subjects, sourceIp);
        AddCard(subjects, accessCode);
        if (pilotId > 0)
        {
            subjects.Add(("card", "pilot:" + pilotId.ToString(CultureInfo.InvariantCulture)));
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetService<ServerDbContext>();
                if (db is not null && AccessCode(db, pilotId) is { Length: > 0 } code) AddCard(subjects, code);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // a missing database must not turn a ban check into a crash
            }
        }
        return _log.Hit(DateTimeOffset.UtcNow, subjects);
    }

    /// <summary>Whether this pilot (and the local access code, when this server has the card) is banned or timed out.
    /// Does not check the submitter's address: a card-server snapshot is not the player's connection.</summary>
    public BanNotice? ForCard(uint pilotId)
    {
        if (pilotId == 0) return null;
        var subjects = new List<(string, string)> { ("card", "pilot:" + pilotId.ToString(CultureInfo.InvariantCulture)) };
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetService<ServerDbContext>();
            if (db is not null && AccessCode(db, pilotId) is { Length: > 0 } code) AddCard(subjects, code);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // a missing database must not turn a leaderboard snapshot into a crash
        }
        return _log.Hit(DateTimeOffset.UtcNow, subjects);
    }

    /// <summary>Extra card forms to store beside the one the operator typed (the other of access code / pilot id).</summary>
    public IEnumerable<string> Aliases(string kind, string subject, ServerDbContext? db)
    {
        if (db is null || kind is not (BanLog.KindCardBan or BanLog.KindCardTimeout)) yield break;
        if (!BanLog.TryCard(subject, out var normalized, out _, out _)) yield break;
        if (normalized.Length <= 10 && uint.TryParse(normalized, NumberStyles.None, CultureInfo.InvariantCulture, out var pilot) && pilot > 0)
        {
            var code = AccessCode(db, pilot);
            if (!string.IsNullOrEmpty(code)) yield return code;
            yield break;
        }
        var card = db.CardProfiles.AsNoTracking().FirstOrDefault(x => x.AccessCode == normalized);
        if (card is null) yield break;
        var wire = ServerInfinite.Matchmaking.PilotId.Wire(card.Id);
        if (wire > 0) yield return "pilot:" + wire.ToString(CultureInfo.InvariantCulture);
    }

    private static string? AccessCode(ServerDbContext db, uint pilot)
    {
        var local = ServerInfinite.Matchmaking.PilotId.LocalCardIdFromInput(pilot);
        if (local <= 0) return null;
        return db.CardProfiles.AsNoTracking().Where(x => x.Id == local).Select(x => x.AccessCode).FirstOrDefault();
    }

    private static void AddIp(List<(string, string)> subjects, string? raw)
    {
        if (BanLog.TryIp(raw, out var ip, out _)) subjects.Add(("ip", ip));
    }

    private static void AddCard(List<(string, string)> subjects, string? raw)
    {
        if (!BanLog.TryCard(raw, out _, out var forms, out _)) return;
        foreach (var f in forms) subjects.Add(("card", f));
    }

    public static string? Source(Microsoft.AspNetCore.Http.HttpContext? http)
    {
        var src = http?.Connection.RemoteIpAddress;
        if (src is { AddressFamily: AddressFamily.InterNetworkV6, IsIPv4MappedToIPv6: true }) src = src.MapToIPv4();
        return src?.ToString();
    }
}
