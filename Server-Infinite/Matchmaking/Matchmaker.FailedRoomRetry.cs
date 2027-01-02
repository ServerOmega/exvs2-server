using System.Security.Cryptography;
using System.Text;
using nue.protocol.mms;
using ServerInfinite.RelayFallback;

namespace ServerInfinite.Matchmaking;

public sealed record FailedPairNotice(int A, int B, string KeyA, string KeyB);
public sealed record FailedPairAvoidance(int Seat, string Peer, double Seconds);

public sealed partial class Matchmaker
{
    /// <summary>Off for an unconfigured engine; OnlineMatching defaults to two distinct failed rooms.</summary>
    public int FailedPairThreshold { get; set; }
    public double FailedPairWindowSeconds { get; set; } = 600;
    public double FailedPairCooldownSeconds { get; set; } = 1800;
    public double FailedPairFallbackSeconds { get; set; } = 90;

    private sealed record RetryCredit(uint Room, string Identity, double Since, double Until);
    private sealed record RetrySnapshot(Unit Unit, string Identity, double Since, double Until, double At)
    {
        public bool Excluded { get; set; }
    }
    private sealed class FailedPairHistory
    {
        public readonly Dictionary<string, double> Rooms = new();
        public double Until;
    }

    private readonly Dictionary<uint, RetryCredit> _retryCredits = new();
    private readonly Dictionary<uint, List<RetrySnapshot>> _retrySnapshots = new();
    private readonly Dictionary<uint, RoomTrack> _retryEndedRooms = new();
    private readonly Dictionary<uint, CurRoom> _retryEndedViews = new();
    private readonly Dictionary<string, Dictionary<uint, double>> _retryAwards = new();
    private readonly Dictionary<string, FailedPairHistory> _failedPairHistory = new();
    private readonly Dictionary<string, (string A, string B)> _failedPairMembers = new();
    private const int RetryStateMax = 4096;
    private const double RetryLifetime = 90, EarlyFailureSeconds = 60;
    private bool _failedPairFallbackPass;
    private readonly Dictionary<uint, double> _retryAdmissionAt = new();

    private bool RetryAdmissionReady(Unit u, double now) =>
        !MixCompletedMatchPriority || u.World != 23 || u.RetrySince == null || u.RetryRoom == 0 ||
        !_retryAdmissionAt.TryGetValue(u.RetryRoom, out var at) || now - at >= 60 ||
        !_retryCredits.Values.Any(c => c.Room == u.RetryRoom && c.Until > now);

    private static double QueueSince(Unit u) => Math.Min(u.RetrySince ?? u.Created, u.MixPrioritySince ?? u.Created);
    private static string RetryHash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..32];
    private static bool RetryKeyValid(string s) => s.Length == 32 && s.All(Uri.IsHexDigit);
    private static string PlayerRetryKey(Unit u, int i, string self) =>
        RetryHash($"retry-player-v1|{HomeOf(u, self)}|{u.Players[i].BanapassportAmId}");
    private static string FailurePairKey(string a, string b) =>
        string.CompareOrdinal(a, b) < 0 ? a + ":" + b : b + ":" + a;
    private static string RetryIdentity(Unit u) => RetryHash(u.Key + "|" + string.Join("|",
        u.Clients.Select((c, i) => $"{(u.World == 23 ? "" : c.NodeId + ":")}{u.Players[i].BanapassportAmId}:{c.PcbSerial}:{NetDiag.Norm(c.GlobalIpaddress)}")
            .OrderBy(x => x, StringComparer.Ordinal)));

    private RoomTrack? RetryRoomTrack(uint room, double now)
    {
        RetryPrune(now);
        return _rooms.GetValueOrDefault(room) ?? _retryEndedRooms.GetValueOrDefault(room);
    }

    private CurRoom? RetryRoomView(uint room, double now)
    {
        RetryPrune(now);
        return _curRooms.GetValueOrDefault(room) ?? _retryEndedViews.GetValueOrDefault(room);
    }

    private void DeadPairFailure(RoomTrack tr, RelayDeadReport rep, double now)
    {
        var room = tr.Room;
        if (!IsFirstHandDeadReason(rep.Reason) || rep.ReporterSlot < 0 || rep.ReporterSlot >= room.Clients.Count) return;
        var targets = rep.Dead.Where(x => x.Slot >= 0 && x.Slot < room.Clients.Count && x.Slot != rep.ReporterSlot)
            .Select(x => x.Slot).Distinct().ToArray();
        if (targets.Length > 0)
            FailedRoomRetry(tr, room.World == 23 ? Array.Empty<int>() : targets,
                targets.Select(s => (rep.ReporterSlot, s)).ToArray(), now, allowLatePairEvidence: true);
    }

    private void RememberRetrySnapshot(Unit u, Room room)
    {
        if (room.Humans != 4 || room.Clients.Count != 4 || u.CustomRoomId > 0) return;
        if (!_retrySnapshots.TryGetValue(room.RoomId, out var snapshots))
        {
            if (_retrySnapshots.Count >= CurrentRoomMax) return;
            _retrySnapshots[room.RoomId] = snapshots = new();
        }
        if (snapshots.Any(x => ReferenceEquals(x.Unit, u))) return;
        snapshots.Add(new RetrySnapshot(u, RetryIdentity(u), QueueSince(u), u.RetryUntil, room.At));
    }

    private void SaveRetryCredit(Unit u, uint room, double now)
    {
        RetryPrune(now);
        var snapshot = _retrySnapshots.GetValueOrDefault(room)?.FirstOrDefault(x => ReferenceEquals(x.Unit, u));
        if (snapshot == null || now - snapshot.At > EarlyFailureSeconds ||
            _roomOutcome.TryGetValue(room, out var outcome) && outcome.Reason == "played" ||
            _retryCredits.Count + u.NodeIds.Count > RetryStateMax) return;
        var identity = snapshot.Identity;
        if (!_retryAwards.TryGetValue(identity, out var awards))
        {
            if (_retryAwards.Count >= RetryStateMax) return;
            _retryAwards[identity] = awards = new();
        }
        if (awards.ContainsKey(room) || awards.Count >= 2) return;
        awards[room] = now;
        var until = snapshot.Until > 0 ? Math.Min(snapshot.Until, now + RetryLifetime) : now + RetryLifetime;
        var since = Math.Max(snapshot.Since, now - Math.Clamp(NoShowPriorityMaxSeconds, 0, 900));
        foreach (var n in u.NodeIds) _retryCredits[n] = new RetryCredit(room, identity, since, until);
        _retryAdmissionAt.TryAdd(room, now);
    }

    private bool ApplyRetryCredit(Unit u, double now)
    {
        RetryPrune(now);
        var keys = u.NodeIds.Where(_retryCredits.ContainsKey).ToArray();
        if (keys.Length == 0)
            keys = _retryCredits.Where(kv => kv.Value.Identity == RetryIdentity(u)).Select(kv => kv.Key).ToArray();
        var credits = keys.Select(n => _retryCredits[n]).Distinct().ToArray();
        foreach (var n in keys) _retryCredits.Remove(n);
        if (credits.Length != 1 || credits[0].Identity != RetryIdentity(u) || credits[0].Until <= now) return false;
        var credit = credits[0];
        u.RetrySince = credit.Since;
        u.RetryUntil = credit.Until;
        u.RetryRoom = credit.Room;
        // The previous room's ordinary rematch delay is not an admission wave for innocent retrying units.
        foreach (var n in u.NodeIds)
            if (_lastSideByNode.TryGetValue(n, out var side) && side.Room == credit.Room) _lastSideByNode.Remove(n);
        return true;
    }

    private void RetryPrune(double now)
    {
        PruneMixPriority(now);
        foreach (var room in _retryAdmissionAt.Where(kv => now - kv.Value > RetryLifetime).Select(kv => kv.Key).ToArray())
            _retryAdmissionAt.Remove(room);
        foreach (var u in _queue.Where(u => u.RetrySince != null && u.RetryUntil > 0 && u.RetryUntil <= now))
        { u.RetrySince = null; u.RetryUntil = 0; u.RetryRoom = 0; }
        foreach (var n in _retryCredits.Where(x => x.Value.Until <= now).Select(x => x.Key).ToArray()) _retryCredits.Remove(n);
        foreach (var room in _retrySnapshots.Where(x => x.Value.Count == 0 ||
                     now - x.Value[0].At > Math.Clamp(CurrentRoomMaxAge, EarlyFailureSeconds, 1800)).Select(x => x.Key).ToArray())
            _retrySnapshots.Remove(room);
        foreach (var room in _retryEndedRooms.Keys.Where(r => !_retrySnapshots.ContainsKey(r)).ToArray())
            _retryEndedRooms.Remove(room);
        foreach (var room in _retryEndedViews.Keys.Where(r => !_retrySnapshots.ContainsKey(r)).ToArray())
            _retryEndedViews.Remove(room);
        foreach (var (key, awards) in _retryAwards.ToArray())
        {
            foreach (var room in awards.Where(x => now - x.Value > 300).Select(x => x.Key).ToArray()) awards.Remove(room);
            if (awards.Count == 0) _retryAwards.Remove(key);
        }
        foreach (var (key, history) in _failedPairHistory.ToArray())
        {
            foreach (var room in history.Rooms.Where(x => now - x.Value > Math.Clamp(FailedPairWindowSeconds, 1, 3600)).Select(x => x.Key).ToArray())
                history.Rooms.Remove(room);
            if (history.Rooms.Count == 0 && history.Until <= now)
            { _failedPairHistory.Remove(key); _failedPairMembers.Remove(key); }
        }
    }

    private void RecordFailedPair(string a, string b, string evidence, double now)
    {
        if (FailedPairThreshold <= 0 || FailedPairCooldownSeconds <= 0 || a == b || !RetryKeyValid(a) || !RetryKeyValid(b)) return;
        RetryPrune(now);
        var key = FailurePairKey(a, b);
        if (!_failedPairHistory.TryGetValue(key, out var history))
        {
            if (_failedPairHistory.Count >= RetryStateMax) return;
            _failedPairHistory[key] = history = new();
            _failedPairMembers[key] = (a, b);
        }
        if (history.Rooms.ContainsKey(evidence)) return;
        if (history.Rooms.Count >= 32) history.Rooms.Remove(history.Rooms.MinBy(x => x.Value).Key);
        history.Rooms[evidence] = now;
        if (history.Rooms.Count >= Math.Clamp(FailedPairThreshold, 1, 32))
            history.Until = now + Math.Clamp(FailedPairCooldownSeconds, 1, 3600);
    }

    private void RetryRoomPlayed(uint room, double now)
    {
        var evidence = _homeCommits.Values.Where(c => c.RoomId == room).Select(c => $"{c.Host}/{room}")
            .Append($"{FedSelfId}/{room}").ToHashSet();
        foreach (var history in _failedPairHistory.Values)
        {
            var removed = false;
            foreach (var key in history.Rooms.Keys.Where(evidence.Contains).ToArray()) removed |= history.Rooms.Remove(key);
            if (!removed) continue;
            history.Until = history.Rooms.Count >= Math.Clamp(FailedPairThreshold, 1, 32)
                ? history.Rooms.Values.Max() + Math.Clamp(FailedPairCooldownSeconds, 0, 3600) : 0;
        }
        foreach (var n in _retryCredits.Where(x => x.Value.Room == room).Select(x => x.Key).ToArray()) _retryCredits.Remove(n);
        foreach (var awards in _retryAwards.Values) awards.Remove(room);
        foreach (var unit in _queue.Where(u => u.RetryRoom == room))
        { unit.RetrySince = null; unit.RetryUntil = 0; unit.RetryRoom = 0; }
        RetryPrune(now);
    }

    private FailedPairAvoidance[] ExportFailedPairs(Unit u, double now)
    {
        RetryPrune(now);
        var output = new List<FailedPairAvoidance>();
        for (var i = 0; i < u.Clients.Count; i++)
        {
            var mine = PlayerRetryKey(u, i, FedSelfId);
            foreach (var (key, pair) in _failedPairMembers)
                if (_failedPairHistory[key].Until > now && (pair.A == mine || pair.B == mine))
                    output.Add(new FailedPairAvoidance(i, pair.A == mine ? pair.B : pair.A,
                        Math.Min(_failedPairHistory[key].Until - now, Math.Clamp(FailedPairCooldownSeconds, 0, 3600))));
        }
        return output.Take(32).ToArray();
    }

    private void RefreshRemoteRetry(Unit u, FedTicketIn ticket, double now)
    {
        u.MixWinnerRoom = MixCompletedMatchPriority && u.World == 23 && double.IsFinite(ticket.WinnerSeconds) &&
            ticket.WinnerSeconds > 0 ? ticket.WinnerRoom : 0;
        u.MixWinnerUntil = u.MixWinnerRoom == 0 ? 0 : now + Math.Clamp(ticket.WinnerSeconds, 0, 90);
        u.RetrySince = now - Math.Clamp(double.IsFinite(ticket.Waited) ? ticket.Waited : 0, 0, 900);
        u.FailedPairAvoidances = ticket.FailedPairs.Where(x => x.Seat >= 0 && x.Seat < u.Clients.Count &&
            RetryKeyValid(x.Peer) && double.IsFinite(x.Seconds) && x.Seconds > 0)
            .Take(32).Select(x => x with { Seconds = Math.Min(x.Seconds, Math.Clamp(FailedPairCooldownSeconds, 0, 3600)) }).ToArray();
        u.FailedPairReceivedAt = now;
    }

    private bool FailedPairAllowed(Unit a, Unit b, double now)
    {
        if (FailedPairThreshold <= 0 || FailedPairCooldownSeconds <= 0) return true;
        // Player-created rooms ignore a past failed connection. Automatic matchmaking still avoids that exact pair
        // while another full room exists; once the wait fallback is the only room, the pair is allowed.
        if (a.CustomRoomId > 0 && b.CustomRoomId > 0) return true;
        var humanFirstFallback = _humanFirstRelax && _humanFirstFailedPairs;
        if ((_qualityFallbackFailedPairs || humanFirstFallback) && (QualityOverdue(a, now) || QualityOverdue(b, now))) return true;
        // Use the *fresh* search age, not recovered priority credit, for starvation fallback.
        if ((_failedPairFallbackPass || humanFirstFallback) &&
            now - Math.Min(a.Created, b.Created) >= Math.Clamp(FailedPairFallbackSeconds, 0, 300)) return true;
        for (var i = 0; i < a.Clients.Count; i++)
            for (var j = 0; j < b.Clients.Count; j++)
            {
                var ka = PlayerRetryKey(a, i, FedSelfId); var kb = PlayerRetryKey(b, j, FedSelfId);
                if (_failedPairHistory.TryGetValue(FailurePairKey(ka, kb), out var h) && h.Until > now) return false;
                if (a.FailedPairAvoidances.Any(x => x.Seat == i && x.Peer == kb && now < a.FailedPairReceivedAt + x.Seconds) ||
                    b.FailedPairAvoidances.Any(x => x.Seat == j && x.Peer == ka && now < b.FailedPairReceivedAt + x.Seconds)) return false;
            }
        return true;
    }

    private void FailedRoomRetry(RoomTrack tr, IReadOnlyCollection<int> excludedSlots,
        IReadOnlyList<(int A, int B)> pairs, double now, bool allowLatePairEvidence = false)
    {
        var room = tr.Room;
        if (room.Humans != 4 || room.Clients.Count != 4 ||
            now < room.At || now - room.At > (allowLatePairEvidence ? Math.Clamp(CurrentRoomMaxAge, EarlyFailureSeconds, 1800) : EarlyFailureSeconds) ||
            _roomOutcome.TryGetValue(room.RoomId, out var outcome) && outcome.Reason == "played" ||
            !_retrySnapshots.TryGetValue(room.RoomId, out var snapshots)) return;
        CrossProposal? proposal = null;
        if (room.FedOffer != null && (!_proposals.TryGetValue(room.FedOffer, out proposal) ||
            proposal.State != "committed" || proposal.CustomRoomId != 0)) return; // homes only trust their recorded host
        var units = snapshots.Select(s => s.Unit).Concat(proposal?.Remote ?? new List<Unit>()).Distinct().ToList();
        string? Key(int slot)
        {
            if (slot < 0 || slot >= room.Clients.Count) return null;
            var client = room.Clients[slot].Client;
            var u = units.FirstOrDefault(x => x.Clients.Contains(client));
            if (u == null) return null;
            return PlayerRetryKey(u, u.Clients.IndexOf(client), FedSelfId);
        }
        var notices = new List<FailedPairNotice>();
        foreach (var (a, b) in pairs)
            if (a != b && Key(a) is { } ka && Key(b) is { } kb)
            {
                RecordFailedPair(ka, kb, $"{FedSelfId}/{room.RoomId}", now);
                notices.Add(new FailedPairNotice(a, b, ka, kb));
            }
        // Late evidence is only a relationship hint: never restart a newer search or recover old battle wait.
        foreach (var snapshot in snapshots.Where(_ => now - room.At <= EarlyFailureSeconds))
        {
            var u = snapshot.Unit;
            if (excludedSlots.Any(s => s >= 0 && s < room.Clients.Count && u.NodeIds.Contains(room.Clients[s].Client.NodeId)))
                snapshot.Excluded = true;
            if (snapshot.Excluded)
            {
                foreach (var n in u.NodeIds)
                    if (_retryCredits.TryGetValue(n, out var credit) && credit.Room == room.RoomId) _retryCredits.Remove(n);
                foreach (var active in _queue.Where(x => x.RetryRoom == room.RoomId && RetryIdentity(x) == snapshot.Identity))
                { active.RetrySince = null; active.RetryUntil = 0; active.RetryRoom = 0; }
            }
            else SaveRetryCredit(u, room.RoomId, now);
            if (u.Room == null && _queue.Contains(u))
            {
                u.Created = now;
                u.RetrySince = null;
                u.RetryUntil = 0;
                u.RetryRoom = 0;
                if (!snapshot.Excluded) ApplyRetryCredit(u, now);
                else u.NoShowHold = true;
            }
        }
        if (proposal != null)
        {
            proposal.RetryFailure = true;
            proposal.RetryRelease |= tr.Released || RoomIsTornDown(room);
            proposal.RetryPairs = proposal.RetryPairs.Concat(notices).Distinct().Take(12).ToArray();
            foreach (var u in proposal.Remote.Where(u => excludedSlots.Any(s => s >= 0 && s < room.Clients.Count &&
                         u.Clients.Contains(room.Clients[s].Client))))
                proposal.RetryExcludedTickets.Add(u.Remote!.TicketId);
            _yieldAborts.Enqueue(proposal);
        }
    }

    /// <summary>A signed host may grant bounded retry credit only for its own exact committed room/ticket.</summary>
    public void NoteFailedRoomRetry(string ticket, string offer, string host, uint roomId, bool excluded,
        IReadOnlyList<FailedPairNotice> pairs, double now, bool releaseRoom)
    {
        lock (_gate)
        {
            if (!_homeCommits.TryGetValue((offer, ticket), out var commit) || commit.Host != host || commit.RoomId != roomId ||
                !_retrySnapshots.TryGetValue(roomId, out var snapshots) || now - commit.Room.At > Math.Clamp(CurrentRoomMaxAge, EarlyFailureSeconds, 1800) ||
                _roomOutcome.TryGetValue(roomId, out var outcome) && outcome.Reason == "played") return;
            var snapshot = snapshots.FirstOrDefault(s => s.Unit.FedTicketId == ticket);
            if (snapshot == null) return;
            var u = snapshot.Unit;
            foreach (var pair in pairs.Take(12))
            {
                if (pair.A < 0 || pair.B < 0 || pair.A >= commit.Room.Clients.Count || pair.B >= commit.Room.Clients.Count || pair.A == pair.B) continue;
                // Every accepted relationship must involve a seat from this ticket and its exact expected identity.
                bool Own(int slot, string key) => u.Clients.FindIndex(c => c.NodeId == commit.Room.Clients[slot].Client.NodeId) is var i &&
                    i >= 0 && PlayerRetryKey(u, i, FedSelfId) == key;
                if (!Own(pair.A, pair.KeyA) && !Own(pair.B, pair.KeyB)) continue;
                RecordFailedPair(pair.KeyA, pair.KeyB, $"{host}/{roomId}", now);
            }
            snapshot.Excluded |= excluded;
            if (!snapshot.Excluded) SaveRetryCredit(u, roomId, now);
            else foreach (var n in u.NodeIds)
                if (_retryCredits.TryGetValue(n, out var credit) && credit.Room == roomId) _retryCredits.Remove(n);
            if (snapshot.Excluded)
                foreach (var active in _queue.Where(x => x.RetryRoom == roomId && RetryIdentity(x) == snapshot.Identity))
                { active.RetrySince = null; active.RetryUntil = 0; active.RetryRoom = 0; }
            if (releaseRoom)
            {
                if (_rooms.TryGetValue(roomId, out var tr)) tr.Released = true;
                RememberEndedRoom(roomId);
            }
        }
    }
}
