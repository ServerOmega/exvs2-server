using System.Net;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Core.Storage;
using Google.Protobuf;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using ServerInfinite.Models.Config;
using CrGame = Exvs2.CardServer.Protocol.Game;
using Wire = nue.protocol.exvs;

namespace ServerInfinite.CardEngine;

/// <summary>
/// CardEngine.Mode = CleanRoom: the cabinets' game requests go to our own card server (exvs2-card-server Core, shared
/// from ServerOmega/exvs2-client as the external/exvs2-client submodule) instead of the legacy handlers. See
/// docs/CARD-ENGINE.md for what moves over and what stays in this process.
/// <para>The game controller still binds the request with this project's wire types (moderation, the structured event
/// log and response signing keep working unchanged). The request is re-encoded to bytes and parsed by the card
/// server's own schema; unknown fields survive both ways because the generated types keep them.</para>
/// <para>Legacy mode never touches this class beyond reading <see cref="Enabled"/>: no database, no threads.</para>
/// </summary>
public sealed class CleanRoomCardServer
{
    private readonly CardServerConfig _config;
    private readonly CardEngineConfigurations _engine;
    private readonly ILoggerFactory _logs;
    private readonly ILogger _log;
    private readonly string _workDir;
    private readonly Func<HttpMessageHandler>? _matchmakerHandler;
    private readonly object _gate = new();
    private GameService? _game;
    private LiveMatchmaking? _rooms;
    private static readonly AsyncLocal<string?> CabHost = new();

    public CleanRoomCardServer(IOptions<CardServerConfig> options, ILoggerFactory logs)
        : this(options.Value, logs, Directory.GetCurrentDirectory(), null) { }

    /// <summary>Tests: a working directory and an optional handler for the card server's calls to the matchmaker.</summary>
    public CleanRoomCardServer(CardServerConfig config, ILoggerFactory logs, string workDir, Func<HttpMessageHandler>? matchmakerHandler)
    {
        _config = config;
        _engine = config.CardEngine ?? new CardEngineConfigurations();
        _logs = logs;
        _log = logs.CreateLogger("CardEngine");
        _workDir = Path.GetFullPath(workDir);
        _matchmakerHandler = matchmakerHandler;
    }

    public bool Enabled => _engine.IsCleanRoom;

    /// <summary>The card store, once started (tests and the first-run import).</summary>
    public CardStore? Cards { get; private set; }
    public LegacyImport.Report? FirstRunImport { get; private set; }

    private string Full(string path) => Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(_workDir, path));

    /// <summary>Opens the card database (and runs the one-time import) on first use. Safe to call from many threads.</summary>
    public GameService Start()
    {
        if (_game is { } ready) return ready;
        lock (_gate)
        {
            if (_game is not null) return _game;
            var lc = BuildConfig();
            Directory.CreateDirectory(lc.DataDir);
            var db = new Database(Path.Combine(lc.DataDir, Database.FileName));
            db.Migrate();
            var cards = new CardStore(db);
            Cards = cards;
            PilotProofSigner.Shared.CardKeyFor = p => cards.FindByPilot(p)?.Key;

            if (_engine.ImportOnFirstRun && cards.CardCount() == 0)
                FirstRunImport = ImportLegacy(cards);

            _rooms = new LiveMatchmaking(lc.Config.Matchmaking, TagSecret(), _logs.CreateLogger("CardEngine.matchmaker"), _matchmakerHandler);
            var game = new GameService(cards, lc, _rooms, _logs.CreateLogger("CardEngine.game"), null, new CardPlayData(db))
            {
                // The legacy handlers always judged class changes on this server.
                ClassProgressionOn = () => true,
                TagSecretFor = _ => TagSecret(),
                GateMatchmaking = FillFromCabHost,
                Positions = new BoardPositions(_matchmakerHandler?.Invoke()),
            };
            DataFixes.RunAll(cards, Path.Combine(lc.DataDir, "backups"), line => _log.LogInformation("{Line}", line));
            try { game.ApplyPendingResults(); } catch (Exception ex) { _log.LogWarning(ex, "card engine: pending result replay failed"); }
            _log.LogInformation("card engine: clean-room card server ready ({Cards} cards, data {Dir})", cards.CardCount(), lc.DataDir);
            _game = game;
            return game;
        }
    }

    /// <summary>Answers one game request. Never throws for a card-server failure: the cab gets ERR_SERVER like before.</summary>
    public async Task<Wire.Response> HandleAsync(Wire.Request request, IPAddress? remote, string? host, CancellationToken ct)
    {
        var game = Start();
        CrGame.Request req;
        try { req = CrGame.Request.Parser.ParseFrom(Encode(request)); }
        catch (InvalidProtocolBufferException ex)
        {
            _log.LogWarning("card engine: request {Type} could not be re-read ({Error})", request.Type, ex.GetType().Name);
            return Failure(request, Wire.Error.ErrRequest, "bad request");
        }
        CrGame.Response resp;
        try
        {
            CabHost.Value = host;
            resp = await game.HandleAsync(req, remote, host, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogError(ex, "card engine: {Type} failed", request.Type);
            return Failure(request, Wire.Error.ErrServer, "server error");
        }
        return Decode(resp.ToByteArray());
    }

    internal static byte[] Encode(Wire.Request request)
    {
        using var ms = new MemoryStream();
        ProtoBuf.Serializer.Serialize(ms, request);
        return ms.ToArray();
    }

    internal static Wire.Response Decode(byte[] bytes) => ProtoBuf.Serializer.Deserialize<Wire.Response>(new ReadOnlyMemory<byte>(bytes));

    private static Wire.Response Failure(Wire.Request request, Wire.Error error, string message) => new()
    {
        Type = request.Type, RequestId = request.RequestId, Error = error, ErrorMsg = message,
    };

    /// <summary>
    /// The card server's settings: the optional cardserver.json, then this server's matchmaking addresses for anything
    /// it leaves empty (OnlineMatching.MatchUrl / StunHost / StunPort, OnlineTag.InviteUrl). The data folder is always
    /// <see cref="CardEngineConfigurations.DataDir"/>.
    /// </summary>
    internal LoadedConfig BuildConfig()
    {
        var path = Full(_engine.ConfigPath);
        var lc = File.Exists(path) ? ConfigLoader.Load(path) : new LoadedConfig(new ServerConfig(), null, _workDir);
        var c = lc.Config;
        c.DataDir = Full(_engine.DataDir);
        var om = _config.OnlineMatching;
        var mm = c.Matchmaking;
        if (om.Enabled)
        {
            if (string.IsNullOrWhiteSpace(mm.MatchUrl)) mm.MatchUrl = om.MatchUrl?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(mm.StunHost)) mm.StunHost = om.StunHost?.Trim() ?? "";
            if (om.StunPort is > 0 and <= 65535) mm.StunPort = (int)om.StunPort;
        }
        if (string.IsNullOrWhiteSpace(mm.TagUrl)) mm.TagUrl = TagUrlFrom(_config.OnlineTag.InviteUrl, mm.MatchUrl);
        if (string.IsNullOrWhiteSpace(mm.Label) || mm.Label == "local") mm.Label = "this-server";
        return lc with { Config = c };
    }

    internal static string TagUrlFrom(string? inviteUrl, string? matchUrl)
    {
        if (!string.IsNullOrWhiteSpace(inviteUrl)) return inviteUrl.Trim();
        var m = matchUrl?.Trim() ?? "";
        return m.EndsWith("/match", StringComparison.OrdinalIgnoreCase) ? m[..^"/match".Length] + "/tag" : "";
    }

    /// <summary>
    /// Like the legacy RegisterPcb: with matching on and no MatchUrl / StunHost set, a cab gets this server at the address
    /// it already used to reach it (http://HOST/match, STUN on HOST).
    /// </summary>
    internal MatchmakingConfig? FillFromCabHost(MatchmakingConfig raw)
    {
        if (!_config.OnlineMatching.Enabled) return raw;
        var host = CabHost.Value;
        if (string.IsNullOrWhiteSpace(host) || (raw.MatchUrl.Length > 0 && raw.StunHost.Length > 0)) return raw;
        var copy = new MatchmakingConfig
        {
            Label = raw.Label, MatchUrl = raw.MatchUrl.Length > 0 ? raw.MatchUrl : $"http://{host}/match",
            TagUrl = raw.TagUrl.Length > 0 ? raw.TagUrl : $"http://{host}/tag",
            TagSecretFile = raw.TagSecretFile, StunHost = raw.StunHost.Length > 0 ? raw.StunHost : HostOnly(host),
            StunPort = raw.StunPort, SendMatchingTag = raw.SendMatchingTag, TimeoutMs = raw.TimeoutMs,
            SubmitLeaderboard = raw.SubmitLeaderboard, SubmitAfterResultSeconds = raw.SubmitAfterResultSeconds,
            SubmitMinMatches = raw.SubmitMinMatches,
        };
        return copy;
    }

    internal static string HostOnly(string host)
    {
        if (host.StartsWith('['))
        {
            var end = host.IndexOf(']');
            return end > 0 ? host[1..end] : host;
        }
        var colon = host.LastIndexOf(':');
        return colon > 0 && host.IndexOf(':') == colon ? host[..colon] : host;
    }

    private string? TagSecret() => string.IsNullOrWhiteSpace(_config.OnlineTag.TagSecret) ? null : _config.OnlineTag.TagSecret.Trim();

    /// <summary>
    /// First run: every card from the legacy database, keeping its identity, pilot id (ServerId x 1,000,000 + card
    /// number) and leaderboard key. Reads a private copy; the legacy database is never written.
    /// </summary>
    private LegacyImport.Report? ImportLegacy(CardStore cards)
    {
        var source = Full(_engine.LegacyDatabase);
        if (!File.Exists(source)) { _log.LogInformation("card engine: no legacy card database to import"); return null; }
        var copy = Path.Combine(Full(_engine.DataDir), "legacy-import-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + ".db");
        try
        {
            using (var from = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Mode = SqliteOpenMode.ReadOnly }.ToString()))
            using (var to = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copy }.ToString()))
            {
                from.Open(); to.Open();
                from.BackupDatabase(to);
            }
            SqliteConnection.ClearAllPools();
            var (salt, hidden) = LegacyImport.BoardFilesNear(source);
            var report = LegacyImport.Run(cards, new LegacyImportOptions
            {
                SourcePath = copy,
                ServerId = Math.Max(0, ServerInfinite.Matchmaking.PilotId.ServerId),
                Apply = true,
                Label = "server",
                LeaderboardSalt = salt ?? LeaderboardSaltOf(),
                HiddenOnBoards = hidden,
            });
            _log.LogInformation("card engine: imported {Imported} of {Total} legacy cards ({Present} already here)",
                report.Imported, report.CardsInSource, report.AlreadyPresent);
            return report;
        }
        catch (Exception ex) when (ex is LegacyImportException or SqliteException or IOException or UnauthorizedAccessException)
        {
            _log.LogError("card engine: legacy import failed ({Error}); starting with no cards. The legacy database was not changed.", ex.Message);
            return null;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(copy); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The leaderboard salt this server uses (Leaderboard.SaltFile, default leaderboard_salt.txt), so imported
    /// cards keep their board rows.</summary>
    private byte[]? LeaderboardSaltOf() =>
        LegacyImport.ReadSalt(Full(string.IsNullOrWhiteSpace(_config.Leaderboard.SaltFile) ? "leaderboard_salt.txt" : _config.Leaderboard.SaltFile));
}
