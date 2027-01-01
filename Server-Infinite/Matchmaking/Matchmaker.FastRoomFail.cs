using nue.protocol.mms;
using ServerInfinite.RelayFallback;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-09 fast room fail] Get players out of a room that cannot connect and back to searching quickly.
/// <list type="bullet">
/// <item>A solo cab that fetched a local 4-human room and then searches again has left (or failed) that room: the room is let
/// go instead of being handed back to it (<see cref="ReleaseRoomOnReentry"/>). Team re-entries keep the room (Nov 26: class-team
/// pairs re-enter out of a loading room that still plays). Cross-server rooms keep <see cref="CrossRoomReleaseReentries"/>.</item>
/// <item>Before the battle, a cab's hook can tell the room's relay which seats it cannot hear (RelayWire.Dead). The room is
/// dropped at once (nobody is handed it again; cabs that never fetched it search again) and, when
/// <see cref="DeadSeatBenchReporters"/> different seats named the same seat, that cab is benched like a repeat failure.</item>
/// </list>
/// </summary>
public sealed partial class Matchmaker
{
    /// <summary>A solo re-entry out of a loading local 4-human room it fetched releases the room. Off here (tests); config default on.</summary>
    public bool ReleaseRoomOnReentry { get; set; }
    /// <summary>Act on the hooks' DEAD reports from the relay. Off here (tests); config default on.</summary>
    public bool DeadSeatReports { get; set; }
    /// <summary>Different seats of one room that must name the same seat before that cab is benched (needs BenchSeconds &gt; 0).
    /// 0 = never bench from reports (the room is still dropped).</summary>
    public int DeadSeatBenchReporters { get; set; } = 2;
    /// <summary>Clock for reports that arrive on the relay thread (the same Stopwatch seconds as the MMS handlers).</summary>
    public Func<double> RelayClock { get; set; } =
        () => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    public int DeadRoomCount { get; private set; }

    /// <summary>Under <c>_gate</c>, from TryKeepInLoadingFourHumanRoom: true when this re-entry lets the room go.</summary>
    private bool ReleaseOnReentry(Room room, Unit incoming, uint node, double now)
    {
        if (!ReleaseRoomOnReentry || incoming.IsTeam || room.FedOffer != null) return false;
        if (!_rooms.TryGetValue(room.RoomId, out var tr) || !tr.Fetched.ContainsKey(node)) return false;
        if (!tr.Released)
        {
            tr.Released = true;
            Log?.Invoke($"PAIR-SEARCH release-room-on-reentry room={room.RoomId} {tr.WorldName} node={node} apply={incoming.ApplyId} " +
                        $"age={now - room.At:0.#}s: the cab fetched the room and searched again; the room is not handed out again");
        }
        return true;
    }

    /// <summary>A DEAD report from the relay (seat numbers are the room's client order, as in the relay session).</summary>
    public void ReportDeadSeats(RelayDeadReport rep, double now)
    {
        lock (_gate)
        {
            if (!DeadSeatReports) return;
            PairTransportRevokeRoom(rep.RoomId);
            if (!_rooms.TryGetValue(rep.RoomId, out var tr))
            {
                if (RetryRoomTrack(rep.RoomId, now) is { } ended)
                    DeadPairFailure(ended, rep, now);
                Log?.Invoke($"ROOM-DEAD room={rep.RoomId} from seat {rep.ReporterSlot} reason={RelayWire.DeadReasonText(rep.Reason)}: no active room here; retained roster checked for pair evidence only");
                return;
            }
            var room = tr.Room;
            string Who(int slot) => slot >= 0 && slot < room.Clients.Count
                ? $"{slot}:{room.Clients[slot].Client.NodeId}{(room.IsForeign(room.Clients[slot].Client) ? "r" : "")}" : $"{slot}:?";
            if (!tr.DeadNoted && !tr.ReleasedBeforeDead && tr.Released)
                tr.ReleasedBeforeDead = true;
            if (rep.ReporterSlot >= 0 && rep.ReporterSlot < tr.DeadReporters.Length)
                foreach (var (slot, _) in rep.Dead)
                    if (slot >= 0 && slot < tr.DeadReporters.Length && slot != rep.ReporterSlot)
                    {
                        tr.DeadReporters[slot] |= 1u << rep.ReporterSlot;
                        if (IsFirstHandDeadReason(rep.Reason)) tr.DeadFirstHand[slot] |= 1u << rep.ReporterSlot;
                    }
            NoteDeadIssues(tr, rep, now);   // room-card words still use their own two-reporter rule
            if (!DeadReportHasQuorum(room, tr, rep))
            {
                Log?.Invoke($"ROOM-DEAD room={room.RoomId} {tr.WorldName} from={Who(rep.ReporterSlot)} " +
                            $"dead=[{string.Join(",", rep.Dead.Select(d => $"{Who(d.Slot)}x{d.Reporters}"))}] " +
                            $"reason={RelayWire.DeadReasonText(rep.Reason)}: waiting for another cab to report the same seat");
                return;
            }
            var first = !tr.DeadNoted;
            if (first) tr.ReleasedBeforeDead = tr.Released;   // [2026-12-13] let go before any DEAD report: the reports name nobody
            tr.Released = true;
            Log?.Invoke($"ROOM-DEAD room={room.RoomId} {tr.WorldName} age={now - room.At:0.#}s from={Who(rep.ReporterSlot)} " +
                        $"dead=[{string.Join(",", rep.Dead.Select(d => $"{Who(d.Slot)}x{d.Reporters}"))}] reason={RelayWire.DeadReasonText(rep.Reason)}" +
                        (first ? (room.FedOffer == null ? ": room dropped, nobody is handed it again" : ": cross-server room released") : ""));
            if (!tr.DeadNoted)
            {
                Relay?.Checkpoint(room.RoomId, "dead");
                tr.DeadNoted = true;
                DeadRoomCount++;
                RecordDeadPairEvidence(tr, rep, now);
                if (room.FedOffer == null && !RoomIsTornDown(room))
                {
                    RememberEndedRoom(room.RoomId);
                    // a cab that never fetched the room would wait on it forever: it searches again in the same unit
                    foreach (var u in _byNode.Values.Where(u => u.Room?.RoomId == room.RoomId).Distinct().ToList())
                    {
                        if (u.NodeIds.Any(tr.Fetched.ContainsKey)) continue;
                        u.Room = null;
                        if (!_queue.Contains(u)) _queue.Add(u);
                        Log?.Invoke($"ROOM-DEAD requeue nodes=[{string.Join(",", u.NodeIds)}] apply={u.ApplyId}: never fetched room {room.RoomId}");
                    }
                    foreach (var k in _statusInMatch.Where(kv => kv.Value.Room == room.RoomId).Select(kv => kv.Key).ToList()) _statusInMatch.Remove(k);
                }
            }
            if (!BenchOn || DeadSeatBenchReporters <= 0) return;
            foreach (var (slot, reporters) in rep.Dead)
            {
                if (reporters < DeadSeatBenchReporters || slot < 0 || slot >= room.Clients.Count) continue;
                var c = room.Clients[slot].Client;
                if (!Unit.IsHuman(c)) continue;
                BenchState st;
                var remote = room.IsForeign(c);
                if (remote)
                {
                    if (!BenchRemoteCabs) continue;
                    var key = tr.Remotes.FirstOrDefault(x => ReferenceEquals(x.C, c)).Key;
                    if (key == null) continue;
                    st = RemoteBenchOf(key, c);   // [2026-12-11] one bench history per cab
                }
                else st = BenchOf(c);
                if (st.Benched && now < st.Until) continue;
                ForgetOldRun(st, now);
                st.LastFail = now;
                var hold = StartBench(st, now, remote);   // [2026-12-11 bench steps]
                tr.FailJudged = true;   // the run-based judgment would count this room again
                Log?.Invoke($"BENCH add {(remote ? "remote " : "")}cab={st.Cab} node={st.Node}{(remote ? "" : $" ip={st.Ip}")} room={room.RoomId} {tr.WorldName}: " +
                            $"{reporters} cabs in the room could not hear it before the match ({RelayWire.DeadReasonText(rep.Reason)}); " +
                            $"held out of matching for {hold:0}s{StepText(st)} (stays in waiting practice, no CPU fill, its team waits)");
            }
        }
    }

    /// <summary>
    /// Same reporter quorum as the hook: two reporters when two other seats can report; a 2-cab room still needs only one.
    /// </summary>
    /// <summary>Record pair evidence for every seat that named a dead seat, once the room is actually dropped.</summary>
    private void RecordDeadPairEvidence(RoomTrack tr, RelayDeadReport rep, double now)
    {
        var room = tr.Room;
        var any = false;
        for (var slot = 0; slot < tr.DeadFirstHand.Length && slot < room.Clients.Count; slot++)
        {
            var mask = tr.DeadFirstHand[slot];
            if (mask == 0) continue;
            for (var reporter = 0; reporter < RelayWireMaxSlots; reporter++)
            {
                if ((mask & (1u << reporter)) == 0) continue;
                any = true;
                DeadPairFailure(tr, new RelayDeadReport(room.RoomId, reporter, new[] { (slot, 1) }, RelayWire.DeadWentSilent), now);
            }
        }
        if (!any) DeadPairFailure(tr, rep, now);
    }

    private const int RelayWireMaxSlots = 8;

    internal static bool DeadReportHasQuorum(Room room, RelayDeadReport rep) =>
        DeadReportHasQuorum(room, null, rep);

    private static bool DeadReportHasQuorum(Room room, RoomTrack? tr, RelayDeadReport rep)
    {
        var humans = room.Clients.Count(c => Unit.IsHuman(c.Client));
        if (humans <= 0) humans = room.Clients.Count;
        foreach (var (slot, reporters) in rep.Dead)
        {
            var others = Math.Max(0, humans - 2);   // seats other than the reporter and the named seat
            var need = others >= 2 ? 2 : 1;
            var counted = reporters;
            if (tr != null && slot >= 0 && slot < tr.DeadReporters.Length)
                counted = Math.Max(counted, System.Numerics.BitOperations.PopCount(tr.DeadReporters[slot]));
            if (counted >= need) return true;
        }
        return false;
    }
}
