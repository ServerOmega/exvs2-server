// [exvs2-lobbies 2026-11-23 federation trust T0] Watch-only result check (docs-local federation-trust-design.md section 5,
// phase T0; docs/FEDERATION-MATCHLOG.md). Each home's players' results become signed result claims; the host of a
// cross-server room compares every side's claim with its signed match record and writes a verdict
// (verified / disputed / incomplete = agree / mismatch / missing) into its log. The verdicts are only counted and shown
// to the operator: this class holds no reference to cards, stats, leaderboards, rooms or anything a Client sees.
// [2026-11-23 confirmed leaderboard] With a ConfirmedLeaderboard attached (Leaderboard.RequireAllCabsConfirm), the same
// verdicts also decide what the leaderboards may show: a match is published only when EVERY human seat of the record
// claimed and all claims agree; the host sends its signed verdict to the other homes, which publish their own players.
// Rooms this matchmaker made (no federation) get the same treatment when RequireAllCabsConfirmLocal is on. Still no
// card or card-server write anywhere: a withheld match only stays off the boards.
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Federation;

public static class FedOutcome
{
    public const string Win = "win", Loss = "loss", Draw = "draw", Abandon = "abandon";
    public static bool Valid(string? o) => o is Win or Loss or Draw or Abandon;
}

public sealed class FedResultWatch
{
    public const string KindRecord = "match-record", KindClaim = "result-claim", KindVerdict = "verdict", KindPeerVerdict = "peer-verdict";
    public const string Verified = "verified", Disputed = "disputed", Incomplete = "incomplete";
    public const int MaxQueue = 10_000;
    /// <summary>A claim's room may be committed a little after the claim's clock (clock skew between servers).</summary>
    private const long SkewSeconds = 300;

    private sealed class Rec
    {
        public string MatchId = "", Host = "";
        public uint RoomId;
        public long CommittedAt;
        /// <summary>[fed-release] matchmaking world (picks the leaderboard when a claim names no board).</summary>
        public int World;
        public readonly Dictionary<string, uint> Gids = new(StringComparer.Ordinal);
        public readonly Dictionary<string, Claim> Claims = new(StringComparer.Ordinal);
        public readonly HashSet<string> Conflicts = new(StringComparer.Ordinal);
        public readonly HashSet<string> Unknown = new(StringComparer.Ordinal);
        public readonly List<string> ClaimHashes = new();
        public bool Final;
        /// <summary>[confirmed leaderboard] A room this matchmaker made (not a cross-server room).</summary>
        public bool Local;
    }

    /// <summary><c>Seen</c>: the other human pilots the claiming cab's game reported (partner + foes), null = not sent.
    /// [2026-11-23 partner verdict] <c>Partner</c>: the wire pilot id of the human partner the claiming cab's game reported
    /// ("0" = its partner was a CPU or it had none), null = not sent (an older card server, or an abandon).</summary>
    private sealed record Claim(string Gid, string Outcome, string By, long At, string EntryHash, HashSet<string>? Seen = null, string? Partner = null);

    private sealed class Orphan
    {
        public string Host = "";
        public uint RoomId;
        public long FirstAt;
        public readonly List<string> ClaimHashes = new();
        public readonly HashSet<string> Gids = new(StringComparer.Ordinal);
        public readonly List<(JsonObject Claim, string Hash)> Claims = new();
    }

    public sealed class Forward
    {
        public JsonObject Claim = null!;
        public string Host = "";
        public long NextAt, Deadline;
        public int Tries;
        /// <summary>[confirmed leaderboard] A host's signed verdict for a peer home (else a claim).</summary>
        public bool IsVerdict;
    }

    private abstract record Work;
    private sealed record RecordWork(JsonObject Record) : Work;
    private sealed record LocalClaimWork(uint Pilot, uint RoomId, string Outcome, string ResultHash, string Source,
        ServerInfinite.Matchmaking.LeaderboardRowRef? Row = null, uint[]? Seen = null, uint? Partner = null) : Work;
    private sealed record PeerClaimWork(JsonObject Claim) : Work;

    private readonly object _gate = new();
    private readonly FedMatchLog _log;
    private readonly FedKey _key;
    private readonly FedMatchLogConfigurations _cfg;
    private readonly Func<DateTimeOffset> _utc;
    private readonly Action<string>? _say;
    private readonly ConcurrentQueue<Work> _queue = new();
    private int _queued;
    private readonly Dictionary<string, Rec> _records = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Host, uint Room), Orphan> _orphans = new();
    private readonly Dictionary<(uint Room, string Gid), string> _localClaims = new();
    private readonly Dictionary<(uint Room, string Gid), long> _localClaimAt = new();
    private readonly Dictionary<string, long> _finalIds = new(StringComparer.Ordinal);
    private readonly List<Forward> _forwards = new();
    private readonly long _startedAt;

    /// <summary>Which server hosts a cross-server room (by the wire block in its id); null = unknown. Set by the node.</summary>
    public Func<uint, string?>? HostOfRoom { get; set; }

    /// <summary>[2026-12-05 hook lock] Hook / bngrw.dll / lmgrw.dll a wire pilot reported (for the disputed-match log line).</summary>
    public Func<uint, DllSet>? DllsOf { get; set; }

    /// <summary>[confirmed leaderboard] The ledger that decides what the boards show (null = watch only, as in T0).</summary>
    public ServerInfinite.Matchmaking.ConfirmedLeaderboard? Ledger { get; set; }
    /// <summary>[confirmed leaderboard] Also watch rooms this matchmaker made (records come from the matchmaker).</summary>
    public bool WatchLocalRooms { get; set; }
    /// <summary>[confirmed leaderboard] Gate on: verdicts decide the boards (not just counted).</summary>
    public bool Gating => Ledger is { Active: true };
    public long LocalUnplayed, VerdictsSent, VerdictsFromPeers, VerdictsRefused;

    // counters (verdict counters are rebuilt from the log at start, so they survive restarts)
    public long VerifiedCount, DisputedCount, IncompleteCount;
    public long ClaimsLocal, ClaimsFromPeers, ClaimsDuplicate, ClaimsConflicting, ClaimsUnknownHost, ClaimsRejected, ClaimsNotFed;
    public long ForwardAcked, ForwardUnsupported, ForwardFailed, QueueDropped, AppendErrors;
    public long RecordsLogged;
    /// <summary>[fed-release] Claims refused because the match record has no such player (never part of a verdict).</summary>
    public long ClaimsNotInRecord;
    private readonly Dictionary<string, long> _reasons = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long V, long D, long I)> _perPeer = new(StringComparer.Ordinal);
    private readonly List<(long At, string Verdict)> _recent = new();

    public FedMatchLog Log => _log;
    public FedMatchLogConfigurations Options => _cfg;
    public string SelfId => _key.ServerId;
    public long WindowSeconds => (long)Math.Clamp(_cfg.ClaimWindowHours * 3600, 60, 30 * 86400);

    public FedResultWatch(FedMatchLog log, FedKey key, FedMatchLogConfigurations cfg, Func<DateTimeOffset>? utc = null, Action<string>? say = null)
    {
        _log = log; _key = key; _cfg = cfg; _utc = utc ?? (() => DateTimeOffset.UtcNow); _say = say;
        _startedAt = _utc().ToUnixTimeSeconds();
        Replay();
    }

    private long Now() => _utc().ToUnixTimeSeconds();

    // ===================== inputs (cheap, thread-safe; the work happens in Pump) =====================

    private bool Enqueue(Work w)
    {
        if (Interlocked.Increment(ref _queued) > MaxQueue)
        {
            Interlocked.Decrement(ref _queued);
            Interlocked.Increment(ref QueueDropped);
            return false;
        }
        _queue.Enqueue(w);
        return true;
    }

    /// <summary>A match record this server built (host, at commit) or verified (home, at commit).</summary>
    public void OnRecord(JsonObject record) => Enqueue(new RecordWork(Normalize(record)));

    /// <summary>[2026-11-23 fed-release] Crash safety: the cross-room record is written (and fsynced) now, before the room
    /// starts, instead of on the next federation tick. A crash right after the commit no longer loses the record (claims
    /// would otherwise find no record and the match could never be confirmed). On a disk error it falls back to the queue.
    /// Local rooms still use <see cref="OnRecord"/>: they are created under the matchmaker lock, where no disk write belongs.</summary>
    public bool RecordNow(JsonObject record)
    {
        var rec = Normalize(record);
        try
        {
            lock (_gate) AppendRecord(rec);
            Interlocked.Increment(ref RecordsWrittenAtCommit);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            lock (_gate) AppendErrors++;
            _say?.Invoke($"matchlog: record not written at commit ({ex.GetType().Name}); queued");
            Enqueue(new RecordWork(rec));
            return false;
        }
    }

    public long RecordsWrittenAtCommit;

    /// <summary>A result this server's card server (or a card server on this matchmaker) saved for one of its pilots.
    /// Only cross-server rooms are watched; anything else is ignored (same-server matches stay exactly as today).</summary>
    public bool OnLocalResult(uint pilotWire, uint roomId, string outcome, string? resultHash, string source,
        ServerInfinite.Matchmaking.LeaderboardRowRef? row = null, IEnumerable<uint>? seen = null, uint? partner = null)
    {
        if (pilotWire == 0 || roomId == 0 || (!ServerInfinite.Matchmaking.Matchmaker.IsFedRoomId(roomId) && !WatchLocalRooms)) { Interlocked.Increment(ref ClaimsNotFed); return false; }
        if (!FedOutcome.Valid(outcome)) { Interlocked.Increment(ref ClaimsRejected); return false; }
        var s = seen?.Where(x => x != 0 && x != pilotWire).Distinct().Take(8).OrderBy(x => x).ToArray();
        return Enqueue(new LocalClaimWork(pilotWire, roomId, outcome, CleanHash(resultHash), source is "card-server" ? source : "local", row, s is { Length: > 0 } ? s : null,
            outcome == FedOutcome.Abandon ? null : partner));
    }

    /// <summary>[confirmed leaderboard] Whether claims for this room are watched (cross-server, or local with the local gate).</summary>
    public bool Watches(uint roomId) => roomId != 0 && (ServerInfinite.Matchmaking.Matchmaker.IsFedRoomId(roomId) || WatchLocalRooms);

    public const string NotInMatch = "not-in-match";

    /// <summary>The wire pilot id in a gid ("{home}/{am_id}"), or 0 if it isn't a number.</summary>
    public static uint PilotOfGid(string gid)
    {
        var i = gid.LastIndexOf('/');
        return i >= 0 && uint.TryParse(gid.AsSpan(i + 1), out var v) ? v : 0;
    }

    /// <summary>
    /// The seat in the record that this claim is for. Exact gid wins; otherwise a unique seat with the same wire
    /// pilot id (a cab that continued into a cross-server tag team is listed under the team's home, but its Client
    /// still claims with this matchmaker's prefix). Null = not in the record (or two seats share the pilot id).
    /// </summary>
    public static string? CanonicalGid(IEnumerable<string> gids, string requested)
    {
        if (string.IsNullOrEmpty(requested)) return null;
        var hit = (string?)null;
        var n = 0;
        var pilot = PilotOfGid(requested);
        foreach (var g in gids)
        {
            if (g == requested) return g;
            if (pilot != 0 && PilotOfGid(g) == pilot) { hit = g; n++; }
        }
        return n == 1 ? hit : null;
    }

    /// <summary>[2026-11-23 fed-release] Claim-time check: null = fine (or no record known yet), <see cref="NotInMatch"/> =
    /// the newest record of this room (any host for a home's own card servers; only ours for a peer's claim) doesn't have
    /// this player, so the claim is refused instead of turning the whole match into a mismatch.
    /// [2026-11-23 result-fixes] A cab whose gid was remapped to the tag-team home is accepted under that seat.</summary>
    public string? CheckClaim(uint roomId, string gid, bool asHost = false)
    {
        if (roomId == 0 || gid.Length == 0) return null;
        lock (_gate)
        {
            var now = Now();
            var rec = FindRecord(SelfId, roomId, gid, now, anyHost: !asHost);
            if (rec is null || CanonicalGid(rec.Gids.Keys, gid) != null) return null;
            ClaimsNotInRecord++;
            return NotInMatch;
        }
    }

    /// <summary>A claim a peer home sent us as the host (already checked by the node: signed by that peer, for its own
    /// players, addressed to us).</summary>
    public void OnPeerClaim(JsonObject claim) => Enqueue(new PeerClaimWork(Normalize(claim)));

    /// <summary>A parsed copy (numbers as JSON numbers, whatever CLR type built them), detached from the caller.</summary>
    private static JsonObject Normalize(JsonObject o) => JsonNode.Parse(o.ToJsonString())!.AsObject();

    public static string CleanHash(string? h) =>
        h is { Length: > 0 and <= 80 } && h.All(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '-' or '_') ? h : "";

    /// <summary>Hash of the saved result fields (no ids, no names): lets two copies of a claim be compared.</summary>
    public static string ResultHash(params object[] fields) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", fields.Select(f => Convert.ToString(f, System.Globalization.CultureInfo.InvariantCulture)))))).ToLowerInvariant()[..32];

    // ===================== pump: append + evaluate =====================

    /// <summary>Write queued records / claims to the log, then write verdicts that are due. Called from the federation tick.</summary>
    public void Pump()
    {
        lock (_gate)
        {
            while (_queue.TryDequeue(out var w))
            {
                Interlocked.Decrement(ref _queued);
                try
                {
                    switch (w)
                    {
                        case RecordWork r: AppendRecord(r.Record); break;
                        case LocalClaimWork c: AppendLocalClaim(c); break;
                        case PeerClaimWork p: AppendPeerClaim(p.Claim); break;
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // one bad item (disk error, malformed input) is dropped and counted; it never stops the matchmaker
                    AppendErrors++;
                    _say?.Invoke($"matchlog: entry dropped ({ex.GetType().Name})");
                }
            }
            try
            {
                ReplayVerdicts();
                Evaluate(Now());
                Trim(Now());
                Ledger?.Expire();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AppendErrors++;
                _say?.Invoke($"matchlog: verdict step failed ({ex.GetType().Name})");
            }
        }
    }

    private void AppendRecord(JsonObject rec)
    {
        var id = (string?)rec["matchId"] ?? "";
        if (id.Length == 0 || _records.ContainsKey(id) || _finalIds.ContainsKey(id)) return;   // the same record twice (commit retried)
        _log.Append(KindRecord, rec, out _);
        RecordsLogged++;
        Ingest(rec);
    }

    private void AppendLocalClaim(LocalClaimWork c)
    {
        var requested = $"{SelfId}/{c.Pilot}";
        var now = Now();
        var rec = FindRecord(SelfId, c.RoomId, requested, now, anyHost: true);
        // [result-fixes] use the record's seat when this cab is listed under the tag-team home (same wire pilot id)
        var gid = rec is null ? requested : CanonicalGid(rec.Gids.Keys, requested) ?? requested;
        if (_localClaims.TryGetValue((c.RoomId, gid), out var prev) && now - _localClaimAt[(c.RoomId, gid)] <= WindowSeconds)
        {
            if (prev == ClaimFingerprint(c.Outcome, c.Partner)) { ClaimsDuplicate++; return; }   // a retried save: nothing new
            ClaimsConflicting++;                                    // a different outcome for the same seat: keep the evidence
        }
        // [fed-release] a claim for a player who isn't in this room's record is refused (counted, not logged, not pending)
        if (rec != null && CanonicalGid(rec.Gids.Keys, requested) is null) { ClaimsNotInRecord++; ClaimsRejected++; return; }
        var local = !ServerInfinite.Matchmaking.Matchmaker.IsFedRoomId(c.RoomId);
        var host = rec?.Host ?? (local ? SelfId : HostOfRoom?.Invoke(c.RoomId));
        var claim = new JsonObject
        {
            ["type"] = "exvs2.result-claim", ["v"] = 1, ["by"] = SelfId, ["host"] = host ?? "", ["roomId"] = c.RoomId,
            ["matchId"] = rec?.MatchId ?? "", ["gid"] = gid, ["outcome"] = c.Outcome, ["resultHash"] = c.ResultHash, ["at"] = now,
            ["src"] = c.Source,
        };
        // [confirmed leaderboard] the cab's own view of who else played (partner + foes); left out when the card server didn't say
        if (c.Seen is { Length: > 0 } seen) claim["seen"] = new JsonArray(seen.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
        // [partner verdict] the cab's in-game partner (0 = CPU / none); left out when the card server didn't say. Older
        // peers verify the signature over the whole object and ignore the field
        if (c.Partner is { } mate) claim["partner"] = mate;
        claim["sig"] = _key.Sign(FedCanonical.Bytes(claim));
        claim = Normalize(claim);
        _log.Append(KindClaim, claim, out var h);
        ClaimsLocal++;
        _localClaims[(c.RoomId, gid)] = ClaimFingerprint(c.Outcome, c.Partner);
        _localClaimAt[(c.RoomId, gid)] = now;
        // the leaderboard row stays on this server (never in the log, never sent): pending until the match is decided
        Ledger?.NoteClaim(c.RoomId, gid, c.Outcome, c.Row, now, rec?.World ?? 0);
        if (host is null) { ClaimsUnknownHost++; return; }
        Attach(claim, h, now);
        if (host != SelfId && _cfg.ForwardClaims)
            _forwards.Add(new Forward { Claim = claim, Host = host, NextAt = now, Deadline = now + WindowSeconds });
    }

    private void AppendPeerClaim(JsonObject claim)
    {
        var id = $"{(uint?)claim["roomId"]}|{(string?)claim["gid"]}|{(string?)claim["outcome"]}|{(long?)claim["at"]}";
        if (!_seenPeerClaims.Add(id)) { ClaimsDuplicate++; return; }   // the same claim forwarded again (retry / restart)
        _log.Append(KindClaim, claim, out var h);
        ClaimsFromPeers++;
        Attach(claim, h, Now());
    }

    private readonly HashSet<string> _seenPeerClaims = new(StringComparer.Ordinal);

    // ===================== state =====================

    private void Ingest(JsonObject rec)
    {
        var id = (string?)rec["matchId"] ?? "";
        if (id.Length == 0 || _records.ContainsKey(id)) return;
        var r = new Rec
        {
            MatchId = id, Host = (string?)rec["host"] ?? "", RoomId = (uint?)rec["roomId"] ?? 0, CommittedAt = (long?)rec["committedAt"] ?? Now(),
            World = int.TryParse(rec["world"]?.ToJsonString(), out var wi) ? wi : 0,
            Final = _finalIds.ContainsKey(id), Local = (string?)rec["scope"] == ServerInfinite.Matchmaking.LeaderboardScope.Local,
        };
        foreach (var side in rec["sides"] as JsonArray ?? new JsonArray())
        {
            var team = (uint?)side?["team"] ?? 0;
            foreach (var g in side?["gids"] as JsonArray ?? new JsonArray())
                if ((string?)g is { Length: > 0 } gid) r.Gids[gid] = team;
        }
        _records[id] = r;
        // claims that arrived before the record (a home that took the room through /status)
        if (r.Host == SelfId && _orphans.Remove((r.Host, r.RoomId), out var o))
            foreach (var (c, h) in o.Claims) Attach(c, h, (long?)c["at"] ?? r.CommittedAt);
    }

    private Rec? FindRecord(string host, uint roomId, string gid, long at, bool anyHost = false) =>
        _records.Values.Where(r => r.RoomId == roomId && (anyHost || r.Host == host) && r.CommittedAt <= at + SkewSeconds && at - r.CommittedAt <= WindowSeconds * 2)
            .OrderByDescending(r => CanonicalGid(r.Gids.Keys, gid) != null).ThenByDescending(r => r.CommittedAt).FirstOrDefault();

    private void Attach(JsonObject claim, string entryHash, long now)
    {
        var host = (string?)claim["host"] ?? "";
        if (host != SelfId) return;   // only the host decides; a home just forwards its own claims
        var roomId = (uint?)claim["roomId"] ?? 0;
        var gid = (string?)claim["gid"] ?? "";
        var at = (long?)claim["at"] ?? now;
        var matchId = (string?)claim["matchId"] ?? "";
        // [2026-11-23 fed-lab] the match id must name a record of the claim's own room: a signed claim for room X that
        // carries room Y's match id must not count toward Y (the signature only proves who sent it, not the pairing)
        var rec = matchId.Length > 0 && _records.TryGetValue(matchId, out var m) && m.Host == SelfId && m.RoomId == roomId ? m : FindRecord(SelfId, roomId, gid, at);
        if (rec is null)
        {
            if (_finalIds.ContainsKey(matchId)) return;   // a late claim for a match already decided
            if (!_orphans.TryGetValue((SelfId, roomId), out var o)) _orphans[(SelfId, roomId)] = o = new Orphan { Host = SelfId, RoomId = roomId, FirstAt = at };
            o.ClaimHashes.Add(entryHash);
            o.Gids.Add(gid);
            o.Claims.Add((claim, entryHash));
            return;
        }
        if (rec.Final) return;
        rec.ClaimHashes.Add(entryHash);
        var outcome = (string?)claim["outcome"] ?? "";
        // [result-fixes] map a remapped tag-team seat (same wire pilot, team-home prefix) onto the record gid
        gid = CanonicalGid(rec.Gids.Keys, gid) ?? gid;
        // [fed-release] a player who isn't in the record: refused at claim time when we can tell (CheckClaim); one that still
        // gets here (sent before the record arrived) is counted but never decides the match, so a stray or griefing claim
        // can't hold back the four cabs who really played
        if (!rec.Gids.ContainsKey(gid)) { rec.ClaimHashes.Remove(entryHash); ClaimsNotInRecord++; return; }
        HashSet<string>? seen = null;
        if (claim["seen"] is JsonArray sa)
        {
            seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var x in sa.Take(8)) { try { if ((uint?)x is uint v and > 0) seen.Add(v.ToString(System.Globalization.CultureInfo.InvariantCulture)); } catch (Exception) { } }
        }
        string? partner = null;
        try { if (outcome != FedOutcome.Abandon && claim["partner"] is JsonValue pv && (uint?)pv is uint pu) partner = pu.ToString(System.Globalization.CultureInfo.InvariantCulture); }
        catch (Exception) { partner = null; }
        if (rec.Claims.TryGetValue(gid, out var had))
        {
            if (had.Outcome != outcome || had.Partner != partner) rec.Conflicts.Add(gid);
            return; // neither a changed outcome nor a changed partner can replace an earlier claim
        }
        rec.Claims[gid] = new Claim(gid, outcome, (string?)claim["by"] ?? "", at, entryHash, seen, partner);
    }

    /// <summary>
    /// Verdict for one record now: null = still waiting.
    /// [confirmed leaderboard] agree needs a claim from EVERY human seat of the record (CPU seats are never in it) and all
    /// of them consistent: one team won and every other team lost (or all drew), nobody's team disagrees with itself, and
    /// each cab's own view of who played (when it sent one) has every other human who finished the match.
    /// Abandon rule: a cab that dropped still claims, as <c>abandon</c> (its game saved no win or loss). An abandon agrees
    /// with whatever its team and the others report and is published as "no win, no loss" for that player; the players
    /// who finished get their result. A team where everyone abandoned counts as the side that didn't finish; if every
    /// seat abandoned it is a no-contest (agree, nothing published).
    /// </summary>
    private (string Verdict, List<string> Reasons, Dictionary<string, string>? Outcomes)? Decide(Rec r, long now)
    {
        var reasons = new List<string>();
        if (r.Unknown.Count > 0) reasons.Add("player-not-in-record");
        if (r.Conflicts.Count > 0) reasons.Add("conflicting-claims");
        var sides = PartnerSides(r, reasons);
        var teams = sides.Values.Distinct().OrderBy(t => t).ToList();
        var teamOutcome = new Dictionary<uint, string>();
        foreach (var t in teams)
        {
            var outs = r.Claims.Values.Where(c => sides[c.Gid] == t && c.Outcome != FedOutcome.Abandon).Select(c => c.Outcome).Distinct().ToList();
            if (outs.Count > 1) reasons.Add("team-disagrees");
            else if (outs.Count == 1) teamOutcome[t] = outs[0];
        }
        if (teamOutcome.Count >= 2)
        {
            var o = teamOutcome.Values.ToList();
            if (o.Count(x => x == FedOutcome.Win) > 1) reasons.Add("both-win");
            if (o.All(x => x == FedOutcome.Loss)) reasons.Add("both-loss");
            if (o.Contains(FedOutcome.Draw) && o.Any(x => x != FedOutcome.Draw)) reasons.Add("draw-vs-result");
        }
        // each cab's view of the roster: every other human that finished must be in it (extra ids = CPU seats, ignored)
        foreach (var c in r.Claims.Values.Where(c => c.Seen != null && c.Outcome != FedOutcome.Abandon))
        {
            var missing = r.Gids.Keys.Where(g => g != c.Gid && !(r.Claims.TryGetValue(g, out var oc) && oc.Outcome == FedOutcome.Abandon))
                .Select(AmOfGid).Where(am => am.Length > 0 && !c.Seen!.Contains(am));
            if (missing.Any()) { reasons.Add("roster-disagrees"); break; }
        }
        var allClaimed = r.Gids.Keys.All(r.Claims.ContainsKey);
        var expired = now - r.CommittedAt > WindowSeconds;
        if (!allClaimed && !expired) return null;
        if (reasons.Count > 0) return (Disputed, reasons.Distinct().ToList(), null);
        if (allClaimed) return (Verified, reasons, r.Gids.Keys.ToDictionary(g => g, g => r.Claims[g].Outcome, StringComparer.Ordinal));
        return (Incomplete, new List<string> { teams.All(teamOutcome.ContainsKey) || r.Claims.Count == 0 ? "missing-cab" : "no-claim-from-a-side" }, null);
    }

    private static string ClaimFingerprint(string outcome, uint? partner) => $"{outcome}|{partner?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "missing"}";

    /// <summary>
    /// [2026-11-23 partner verdict] Four class-solo cabs can report mutually consistent teams different from the planned
    /// record (5 of 8 live cross-server matches today). Never infer partners from winners. Use the game's pairs only
    /// when every non-abandon claim supplies its partner, and require reciprocity and exactly two disjoint teams. A 0
    /// means no human partner (CPU / 1v1), not an old Client. With mixed versions keep the planned teams ONLY when all
    /// supplied partners agree with that record. A partial re-pair is withheld, never guessed. Missing claims still
    /// wait for the ordinary claim window, and abandon retains the old, conservative record-based rule.
    /// </summary>
    private static Dictionary<string, uint> PartnerSides(Rec r, List<string> reasons)
    {
        var supplied = r.Claims.Values.Where(c => c.Partner != null).ToList();
        if (supplied.Count == 0) return r.Gids; // legacy: no partner information
        var byPilot = r.Gids.Keys.GroupBy(AmOfGid).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        if (byPilot.Values.Any(g => g.Count != 1)) { reasons.Add("partner-ambiguous-pilot"); return r.Gids; }
        var complete = r.Gids.Keys.All(g => r.Claims.TryGetValue(g, out var c) && c.Partner != null);
        var sides = new Dictionary<string, uint>(StringComparer.Ordinal);
        uint side = 0;
        foreach (var c in supplied)
        {
            var mate = c.Partner!;
            if (mate == AmOfGid(c.Gid)) { reasons.Add("partner-is-self"); continue; }
            string? mg = null;
            if (mate != "0")
            {
                if (!byPilot.TryGetValue(mate, out var gids)) { reasons.Add("partner-not-in-record"); continue; }
                mg = gids[0];
                // If the other side supplied a partner it MUST point back, even in a mixed-version room
                if (r.Claims.TryGetValue(mg, out var other) && other.Partner != null && other.Partner != AmOfGid(c.Gid))
                    reasons.Add("partner-not-mutual");
            }
            if (!complete)
            {
                // An older Client didn't say: a one-way report cannot authorize replacing the recorded teams
                var recordedMates = r.Gids.Where(x => x.Key != c.Gid && x.Value == r.Gids[c.Gid]).Select(x => x.Key).ToList();
                if (mg == null ? recordedMates.Count != 0 : recordedMates.Count != 1 || recordedMates[0] != mg)
                    reasons.Add("partner-incomplete-record-disagrees");
                continue;
            }
            if (!sides.ContainsKey(c.Gid))
            {
                sides[c.Gid] = side;
                if (mg != null)
                {
                    if (sides.ContainsKey(mg)) reasons.Add("partner-overlapping-pairs");
                    else sides[mg] = side;
                }
                side++;
            }
        }
        if (!complete) return r.Gids;
        if (sides.Count != r.Gids.Count || sides.Values.Distinct().Count() != 2) reasons.Add("partner-team-count");
        // For invalid topology use a total map to keep diagnostics safe; the reasons above always withhold the result
        return sides.Count == r.Gids.Count ? sides : r.Gids;
    }

    private static string AmOfGid(string gid) => gid.LastIndexOf('/') is var i and > 0 && i < gid.Length - 1 ? gid[(i + 1)..] : "";

    private void Evaluate(long now)
    {
        foreach (var r in _records.Values.Where(r => !r.Final && r.Host == SelfId).ToList())
        {
            // [confirmed leaderboard] a local room nobody ever claimed was never played (cancelled, or cards without a card
            // server that reports): nothing to decide or publish, so no verdict (it would only be noise in the counts)
            if (r.Local && r.Claims.Count == 0 && r.Unknown.Count == 0 && now - r.CommittedAt > WindowSeconds)
            {
                r.Final = true;
                LocalUnplayed++;
                continue;
            }
            if (Decide(r, now) is not { } d) continue;
            var peers = r.Gids.Keys.Select(HomeOfGid).Where(h => h != SelfId && h.Length > 0).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
            WriteVerdict(r.MatchId, r.RoomId, d.Verdict, d.Reasons, r.ClaimHashes, r.Gids.Count, r.Claims.Count, r.Gids.Values.Distinct().Count(), peers,
                r.Gids.Keys.ToList(), d.Outcomes, r.CommittedAt, r.Local);
            r.Final = true;
        }
        foreach (var (k, o) in _orphans.Where(kv => now - kv.Value.FirstAt > WindowSeconds).ToList())
        {
            var peers = o.Gids.Select(HomeOfGid).Where(h => h != SelfId && h.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            WriteVerdict($"{o.Host}/{o.RoomId}/no-record", o.RoomId, Disputed, new List<string> { "no-record" }, o.ClaimHashes, 0, o.Gids.Count, 0, peers,
                o.Gids.ToList(), null, o.FirstAt, !ServerInfinite.Matchmaking.Matchmaker.IsFedRoomId(o.RoomId));
            _orphans.Remove(k);
        }
    }

    private void WriteVerdict(string matchId, uint roomId, string verdict, List<string> reasons, List<string> claimHashes, int players, int claimed, int teams, List<string> peers,
        List<string> gids, Dictionary<string, string>? outcomes, long committedAt, bool local)
    {
        if (!_finalIds.TryAdd(matchId, Now())) return;
        var gating = Gating;
        var body = new JsonObject
        {
            ["type"] = "exvs2.verdict", ["v"] = 1, ["matchId"] = matchId, ["host"] = SelfId, ["roomId"] = roomId, ["verdict"] = verdict,
            ["reasons"] = new JsonArray(reasons.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
            ["claims"] = new JsonArray(claimHashes.Distinct().Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
            ["players"] = players, ["claimed"] = claimed, ["teams"] = teams,
            ["peers"] = new JsonArray(peers.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
            ["observeOnly"] = !gating,
        };
        if (gating)
        {
            // [confirmed leaderboard] what the homes need to publish their own players (opaque gids, as in the record)
            body["scope"] = local ? ServerInfinite.Matchmaking.LeaderboardScope.Local : ServerInfinite.Matchmaking.LeaderboardScope.Cross;
            body["committedAt"] = committedAt;
            body["gids"] = new JsonArray(gids.OrderBy(g => g, StringComparer.Ordinal).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
            if (outcomes != null)
            {
                var o = new JsonObject();
                foreach (var (g, v) in outcomes.OrderBy(kv => kv.Key, StringComparer.Ordinal)) o[g] = v;
                body["outcomes"] = o;
            }
            body["sig"] = _key.Sign(FedCanonical.Bytes(body));
        }
        _log.Append(KindVerdict, body, out _);
        Count(body, Now());
        _say?.Invoke($"matchlog: verdict {verdict}{(reasons.Count > 0 ? " (" + string.Join(",", reasons) + ")" : "")} room={roomId} claimed={claimed}/{players}{(gating ? "" : " (watch only)")}");
        if (verdict != Verified && DllsOf is { } dlls)
        {
            var seats = gids.Select(HookLock.PilotOfGid).Where(id => id is > 0).Select(id =>
            {
                try { return dlls(id!.Value); }
                catch (Exception) { return DllSet.Empty; }
            });
            _say?.Invoke(HookLock.DisputeLine(roomId, verdict, reasons, seats));
        }
        if (gating) Publish(body);
    }

    /// <summary>[confirmed leaderboard] Host side, after a verdict: our own players go to our ledger; every other home gets
    /// the signed verdict (retried until the window ends; a home that can't take it withholds its players on its own).</summary>
    private void Publish(JsonObject verdict)
    {
        var gids = (verdict["gids"] as JsonArray ?? new JsonArray()).Select(x => (string?)x ?? "").Where(x => x.Length > 0).ToList();
        ApplyVerdict(verdict, gids);
        if (!_cfg.ForwardClaims) return;
        var now = Now();
        foreach (var peer in gids.Select(HomeOfGid).Where(h => h.Length > 0 && h != SelfId).Distinct(StringComparer.Ordinal))
            _forwards.Add(new Forward { Claim = verdict, Host = peer, NextAt = now, Deadline = now + WindowSeconds, IsVerdict = true });
    }

    private void ApplyVerdict(JsonObject verdict, List<string> gids)
    {
        if (Ledger is null) return;
        Dictionary<string, string>? outcomes = null;
        if ((string?)verdict["verdict"] == Verified && verdict["outcomes"] is JsonObject o)
            outcomes = o.Where(kv => kv.Value is JsonValue).ToDictionary(kv => kv.Key, kv => (string?)kv.Value ?? "", StringComparer.Ordinal);
        var reasons = (verdict["reasons"] as JsonArray ?? new JsonArray()).Select(x => (string?)x ?? "").Where(x => x.Length > 0).ToList();
        var why = (string?)verdict["verdict"] switch
        {
            Verified => "",
            Incomplete => "missing",
            _ => reasons.Count > 0 ? "mismatch:" + reasons[0] : "mismatch",
        };
        var matchId = (string?)verdict["matchId"] ?? "";
        var roomId = (uint?)verdict["roomId"] ?? 0;
        // [result-fixes] a remapped tag-team seat is logged under the team-home gid, but the claim and the card's
        // snapshot live on this matchmaker (the cab's real home). Count it as ours when we took the local claim.
        var ours = gids.Where(g => HomeOfGid(g) == SelfId || _localClaims.ContainsKey((roomId, g)));
        Ledger.Decide(matchId, roomId, (long?)verdict["committedAt"] ?? Now(),
            ours, outcomes, why, _records.TryGetValue(matchId, out var rec) ? rec.World : 0);
    }

    private readonly HashSet<string> _peerVerdicts = new(StringComparer.Ordinal);
    /// <summary>[fed-release] <see cref="OnPeerVerdict"/>: the verdict names no match this home has a record of.</summary>
    public const string PeerVerdictNoRecord = "no-record";

    /// <summary>
    /// [confirmed leaderboard] Home side: a peer host's verdict for a room it hosted, already checked by the node (sent and
    /// signed by that host, about its own match id). Our players are published only if the verdict is agree, it lists the
    /// same players as the record we verified at commit (when we still have it), and each of our players' outcome is what
    /// our own card server claimed (the ledger checks that). Kept in our log as evidence. Idempotent by match id.
    /// </summary>
    public string OnPeerVerdict(JsonObject verdict)
    {
        verdict = Normalize(verdict);
        var matchId = (string?)verdict["matchId"] ?? "";
        var host = (string?)verdict["host"] ?? "";
        uint roomId;
        try { roomId = (uint?)verdict["roomId"] ?? 0; } catch (Exception ex) when (ex is FormatException or InvalidOperationException or OverflowException) { roomId = 0; }
        lock (_gate)
        {
            // [2026-11-23 fed-release] a verdict counts only for a match this home itself took part in: the host-signed record
            // we verified at commit, with this exact match id, from the same host, for the same cross-server room. Anything
            // else (a peer "deciding" a room it didn't host, one of our own local rooms, a made-up match id) is refused and
            // never touches the boards; it doesn't use up the match id either, so the real host's verdict still counts.
            if (!_records.TryGetValue(matchId, out var rec) || rec.Local || rec.Host != host || rec.RoomId != roomId || rec.Host == SelfId)
                return PeerVerdictNoRecord;
            if (!_peerVerdicts.Add(matchId)) { ClaimsDuplicate++; return "duplicate"; }
            verdict["committedAt"] = rec.CommittedAt;   // our own record's time, not the sender's
            var gids = (verdict["gids"] as JsonArray ?? new JsonArray()).Select(x => (string?)x ?? "").Where(x => x.Length is > 0 and <= 120).ToList();
            if (!rec.Gids.Keys.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(gids.OrderBy(x => x, StringComparer.Ordinal), StringComparer.Ordinal))
            {
                verdict["verdict"] = Disputed;
                verdict["reasons"] = new JsonArray(JsonValue.Create("record-mismatch"));
                verdict.Remove("outcomes");
            }
            try { _log.Append(KindPeerVerdict, Normalize(verdict), out _); } catch (IOException) { AppendErrors++; }
            VerdictsFromPeers++;
            ApplyVerdict(verdict, gids);
            return "ok";
        }
    }

    private void Count(JsonObject v, long at)
    {
        var verdict = (string?)v["verdict"] ?? "";
        switch (verdict)
        {
            case Verified: VerifiedCount++; break;
            case Disputed: DisputedCount++; break;
            case Incomplete: IncompleteCount++; break;
            default: return;
        }
        foreach (var r in v["reasons"] as JsonArray ?? new JsonArray())
            if ((string?)r is { Length: > 0 and <= 40 } s) _reasons[s] = _reasons.GetValueOrDefault(s) + 1;
        foreach (var p in v["peers"] as JsonArray ?? new JsonArray())
        {
            if ((string?)p is not { Length: > 0 and <= 80 } id) continue;
            var c = _perPeer.GetValueOrDefault(id);
            _perPeer[id] = verdict == Verified ? (c.V + 1, c.D, c.I) : verdict == Disputed ? (c.V, c.D + 1, c.I) : (c.V, c.D, c.I + 1);
        }
        _recent.Add((at, verdict));
    }

    private static string HomeOfGid(string gid) => gid.IndexOf('/') is var i and > 0 ? gid[..i] : "";

    /// <summary>Forget decided matches and stale state (the log keeps everything; memory stays small).</summary>
    private void Trim(long now)
    {
        foreach (var r in _records.Values.Where(r => (r.Final || r.Host != SelfId) && now - r.CommittedAt > WindowSeconds * 2).ToList())
            _records.Remove(r.MatchId);
        foreach (var k in _localClaimAt.Where(kv => now - kv.Value > WindowSeconds * 2).Select(kv => kv.Key).ToList())
        {
            _localClaimAt.Remove(k);
            _localClaims.Remove(k);
        }
        if (_seenPeerClaims.Count > 100_000) _seenPeerClaims.Clear();
        if (_peerVerdicts.Count > 100_000) _peerVerdicts.Clear();   // the ledger itself dedupes by (match id, player)
        _recent.RemoveAll(x => now - x.At > 86400);
        foreach (var id in _finalIds.Where(kv => now - kv.Value > WindowSeconds * 2).Select(kv => kv.Key).ToList())
            _finalIds.Remove(id);
    }

    // ===================== startup replay =====================

    private void Replay()
    {
        var now = Now();
        var claims = new List<(JsonObject Claim, string Hash)>();
        long n = 0;
        foreach (var e in _log.ReadAll())
        {
            if ((string?)e["log"] != SelfId || e["body"] is not JsonObject body) continue;
            n++;
            switch ((string?)e["kind"])
            {
                case KindRecord: RecordsLogged++; Ingest(body); break;
                case KindClaim: claims.Add((body, FedMatchLog.HashOf(e))); break;
                case KindVerdict:
                    if ((string?)body["matchId"] is { Length: > 0 } id && _finalIds.TryAdd(id, (long?)e["at"] ?? now))
                    {
                        if (_records.TryGetValue(id, out var r)) r.Final = true;
                        Count(body, (long?)e["at"] ?? now);
                        // [confirmed leaderboard] a gated verdict: re-apply our players (the ledger ignores what it already has)
                        // and re-send it to the other homes while the window lasts (they dedupe)
                        if (body["sig"] is not null && body["gids"] is JsonArray && now - ((long?)e["at"] ?? now) <= WindowSeconds * 2)
                            _replayVerdicts.Add(body);
                    }
                    break;
                case KindPeerVerdict:
                    if ((string?)body["matchId"] is { Length: > 0 } pid) _peerVerdicts.Add(pid);
                    break;
            }
        }
        foreach (var r in _records.Values) if (_finalIds.ContainsKey(r.MatchId)) r.Final = true;
        foreach (var (c, h) in claims)
        {
            var by = (string?)c["by"] ?? "";
            var at = (long?)c["at"] ?? now;
            if (by == SelfId)
            {
                ClaimsLocal++;
                var key = ((uint?)c["roomId"] ?? 0, (string?)c["gid"] ?? "");
                _localClaims[key] = ClaimFingerprint((string?)c["outcome"] ?? "", (uint?)c["partner"]);
                _localClaimAt[key] = at;
                var host = (string?)c["host"] ?? "";
                // a claim for a peer's room may not have reached it before the restart: send it again (the host dedupes)
                if (host.Length > 0 && host != SelfId && _cfg.ForwardClaims && now - at <= WindowSeconds)
                    _forwards.Add(new Forward { Claim = c, Host = host, NextAt = now, Deadline = at + WindowSeconds });
            }
            else
            {
                ClaimsFromPeers++;
                _seenPeerClaims.Add($"{(uint?)c["roomId"]}|{(string?)c["gid"]}|{(string?)c["outcome"]}|{(long?)c["at"]}");
            }
            Attach(c, h, now);
        }
        if (n > 0) _say?.Invoke($"matchlog: replayed {n} entries (head n={_log.HeadN}), {_records.Count(r => !r.Value.Final && r.Value.Host == SelfId)} match(es) waiting for claims");
    }

    private readonly List<JsonObject> _replayVerdicts = new();

    /// <summary>[confirmed leaderboard] After a restart: gated verdicts of the last window go to the ledger again (no-op for
    /// what it already has) and to the other homes again (they dedupe). Runs once, on the first pump with a ledger.</summary>
    private void ReplayVerdicts()
    {
        if (_replayVerdicts.Count == 0 || Ledger is null) return;
        var now = Now();
        foreach (var v in _replayVerdicts)
        {
            var gids = (v["gids"] as JsonArray ?? new JsonArray()).Select(x => (string?)x ?? "").Where(x => x.Length > 0).ToList();
            ApplyVerdict(v, gids);
            if (!_cfg.ForwardClaims || now - ((long?)v["committedAt"] ?? now) > WindowSeconds) continue;
            foreach (var peer in gids.Select(HomeOfGid).Where(h => h.Length > 0 && h != SelfId).Distinct(StringComparer.Ordinal))
                _forwards.Add(new Forward { Claim = v, Host = peer, NextAt = now, Deadline = now + WindowSeconds, IsVerdict = true });
        }
        _replayVerdicts.Clear();
    }

    // ===================== forwarding (the node sends) =====================

    public List<Forward> DueForwards()
    {
        var now = Now();
        lock (_gate)
        {
            foreach (var f in _forwards.Where(f => now > f.Deadline).ToList()) { _forwards.Remove(f); ForwardFailed++; }
            return _forwards.Where(f => f.NextAt <= now).Take(50).ToList();
        }
    }

    public void ForwardDone(Forward f, bool ok, bool unsupported)
    {
        lock (_gate)
        {
            if (ok || unsupported)
            {
                _forwards.Remove(f);
                if (f.IsVerdict) { if (ok) VerdictsSent++; }
                else if (ok) ForwardAcked++; else ForwardUnsupported++;
                return;
            }
            f.Tries++;
            f.NextAt = Now() + (long)Math.Min(300, 5 * Math.Pow(2, Math.Min(6, f.Tries - 1)));
        }
    }

    // ===================== operator view =====================

    public JsonObject StatusJson(bool verify = false)
    {
        lock (_gate)
        {
            var now = Now();
            var pending = _records.Values.Where(r => !r.Final && r.Host == SelfId).ToList();
            var reasons = new JsonObject();
            foreach (var (k, v) in _reasons.OrderBy(k => k.Key, StringComparer.Ordinal)) reasons[k] = v;
            var peers = new JsonArray();
            foreach (var (id, c) in _perPeer.OrderBy(k => k.Key, StringComparer.Ordinal))
                peers.Add(new JsonObject { ["serverId"] = id, ["agree"] = c.V, ["mismatch"] = c.D, ["missing"] = c.I,
                    ["mismatchRate"] = c.V + c.D + c.I > 0 ? Math.Round(100.0 * c.D / (c.V + c.D + c.I), 1) : null });
            var o = new JsonObject
            {
                ["enabled"] = true, ["observeOnly"] = !Gating,
                ["logId"] = SelfId, ["headN"] = _log.HeadN, ["firstN"] = _log.FirstN, ["segments"] = _log.SegmentCount, ["sizeBytes"] = _log.SizeBytes,
                ["maxBytes"] = (long)Math.Clamp(_cfg.MaxSegmentKb, 16, 1024 * 1024) * 1024L * Math.Clamp(_cfg.MaxSegments, 2, 100_000),
                ["claimWindowHours"] = _cfg.ClaimWindowHours,
                ["agree"] = VerifiedCount, ["mismatch"] = DisputedCount, ["missing"] = IncompleteCount,
                ["pending"] = pending.Count, ["pendingMismatching"] = pending.Count(r => Decide(r, long.MaxValue / 4) is { Verdict: Disputed }),
                ["last24h"] = new JsonObject
                {
                    ["agree"] = _recent.Count(x => x.Verdict == Verified), ["mismatch"] = _recent.Count(x => x.Verdict == Disputed),
                    ["missing"] = _recent.Count(x => x.Verdict == Incomplete),
                },
                ["reasons"] = reasons, ["peers"] = peers,
                ["records"] = RecordsLogged, ["claimsLocal"] = ClaimsLocal, ["claimsFromPeers"] = ClaimsFromPeers, ["claimsDuplicate"] = ClaimsDuplicate,
                ["claimsConflicting"] = ClaimsConflicting, ["claimsUnknownHost"] = ClaimsUnknownHost, ["claimsRejected"] = ClaimsRejected, ["claimsNotInRecord"] = ClaimsNotInRecord, ["recordsAtCommit"] = Interlocked.Read(ref RecordsWrittenAtCommit),
                ["noRecordWaiting"] = _orphans.Count,
                ["watchLocalRooms"] = WatchLocalRooms, ["localUnplayed"] = LocalUnplayed,
                ["verdictsSent"] = VerdictsSent, ["verdictsFromPeers"] = VerdictsFromPeers, ["verdictsRefused"] = VerdictsRefused,
                ["forwardVerdictsWaiting"] = _forwards.Count(f => f.IsVerdict),
                ["leaderboard"] = Ledger?.StatusJson(),
                ["forwardWaiting"] = _forwards.Count(f => !f.IsVerdict), ["forwardAcked"] = ForwardAcked, ["forwardUnsupported"] = ForwardUnsupported, ["forwardFailed"] = ForwardFailed,
                ["queueDropped"] = QueueDropped, ["appendErrors"] = AppendErrors, ["tornTailsCut"] = _log.TornTailsCut,
                ["openNotes"] = new JsonArray(_log.OpenNotes.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                ["runningSeconds"] = now - _startedAt,
            };
            if (verify)
            {
                var v = _log.Verify();
                o["chain"] = new JsonObject { ["ok"] = v.Ok, ["entries"] = v.Entries, ["firstN"] = v.FirstN, ["headN"] = v.HeadN, ["error"] = v.Error, ["badAt"] = v.BadAt };
            }
            return o;
        }
    }
}
