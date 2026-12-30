# Failed-room queue recovery and soft pair avoidance

These policies address two reports: losing a queue position after a pre-battle
connection failure, and repeatedly getting matched into failing rooms with the same
people. Neither policy identifies a guilty player or creates a ban list. The
reported session included both failed and completed rooms with overlapping players;
there is no evidence that one person explains all failures.

## What was missing

The no-show path already remembered a player's wait for their next search.
Authenticated relay DEAD reports and several other early room-ending paths did
not. A fresh `EntryMatching` normally appended a new unit, losing that ordering
and starting the local-first federation wait again. The ordinary rematch delay
could also hold former room members apart even when their previous room never
connected. There is no global “wait one battle round” admission gate: depleted
compatible queues and these delays can look like waiting a whole round.

## Queue recovery

For four-human public-queue rooms, the server snapshots each unit's original queue
priority when assigning the room. A known early failure can restore that priority
on the next accepted entry, without changing who may match or extending the fresh
search's timeout:

- Supported signals: an unfetched-room cancel, an early accepted cancel/drop, a
  no-show decision, and a first-hand authenticated relay DEAD report.
- Recovery is limited to the first 60 seconds after room creation and never
  awarded after a known played/result outcome. Time alone cannot establish
  whether a short battle actually started.
- On a DEAD relationship, the named missing targets get no priority bonus.
  The first-hand reporter and other unaffected units can recover their earned
  wait. A report is not a fault verdict: the two-recovery/fixed-expiry limit and
  all existing bench/freshness checks also apply to reporters, so reporting
  trouble cannot create unlimited priority.
- A canceled/no-show/reported-drop unit gets no bonus. Fixed teams stay intact:
  if one member is involved, the team's unit gets no priority bonus.
- Credit is bound to the exact original player(s), cabinet serial/source tuple,
  node epoch, team composition and matching key/mode. It cannot be stolen by
  guessing a node ID, carried to another mode or used after changing partner.
- Carry at most `NoShowPriorityMaxSeconds` (existing default 60 seconds). A credit
  is consumed once and expires after 90 seconds; subsequent recoveries in the
  same chain cannot extend that deadline. At most two distinct failed rooms
  award credit to the same exact unit identity in five minutes. Duplicate
  reports do not replenish it.
- The fresh search keeps its own creation time and timeout. Recovered priority
  controls local ordering and the wait exported to federation; a separate
  `searchAge` keeps widening/timeout and soft-fallback age distinct. Old waiting
  players still outrank a smaller recovered credit.
- Credited units do not serve the previous failed room's ordinary rematch delay
  or repeat the federation local-first wait they already earned. Existing
  compatibility, ping, source, netcode, bench/quarantine, reservation, freshness,
  no-CPU and team-integrity rules remain in force.

This makes an innocent player eligible for the **next available compatible room**,
not a promise to produce missing opponents or override filters. It does not undo
a room already assigned before that player re-enters.

When a fetched room is explicitly marked torn down, its next `CheckMatching`
releases the old search unit and returns `MatchCanceled`, allowing the cabinet
to enter a fresh search immediately. Merely clearing the unit's room left it
outside the queue while answering empty successful polls until its original
matching timeout. This also covers a home server receiving the committed host's
`retryRelease` after an early re-entry was kept in the loading room. It does not
cancel a room based only on age, issue badges, or a peer's missing traffic.

## Soft pair avoidance

`CardServerConfig.OnlineMatching` settings:

| Key | Default | Meaning |
|---|---:|---|
| `FailedPairThreshold` | `2` | Distinct failed rooms within the window needed to activate avoidance. `0` disables avoidance, not queue recovery. Clamped to 1-32 when enabled. |
| `FailedPairWindowSeconds` | `600` | Failure-counting window (1-3600 seconds). |
| `FailedPairCooldownSeconds` | `1800` | Avoidance period after reaching the threshold (up to 3600 seconds; nonpositive disables avoidance). |
| `FailedPairFallbackSeconds` | `90` | Fresh wait before an avoided relationship may match if no alternative can form (0-300 seconds). Recovered priority does not satisfy this wait. |

The unconfigured `Matchmaker` engine leaves avoidance off, like other optional
production policies; `Program` applies these operator defaults.

Only observed relationships are recorded, not every pair of people who happened
to be in a failed room. A first-hand DEAD reporter/target edge records that
relationship. An explicitly absent, canceled or reported-dropped seat records its
relationships to the other units in the room. The same room counts once per pair,
and second-hand relay reports do not invent evidence.

The first matching pass searches without avoided pairs, including federated
alternatives. A fallback pass allows them only after the configured fresh wait;
an available alternative still wins even after that wait. Fixed human partners
who deliberately queue together are not split or banned from teaming up. The
policy controls pairings **between queue units**, not a team's chosen composition.

With the 0.7.5 defaults, `MinimizeHumanWait=true` can yield immediately when the
avoided pair is the only full-human room. Independently, `QualityFallback=true`
yields after strictly more than 30 seconds if no alternative full room exists.
`FailedPairFallbackSeconds` is not a guaranteed minimum separation with these
policies enabled. Custom rooms bypass avoidance immediately. This is a preference
for an available different roster, not a hard guarantee that two people never meet.

Known played rooms are excluded. Explicit failed-battle drop reports can add pair
evidence later in a tracked room's lifetime, but never mint old-battle queue credit.
If an apparently failed room recovers and later supplies a valid local or
authorized peer result report, its provisional failure evidence and unused retry
credit are retracted. A DEAD report followed by a completed battle is not retained
as a failed encounter.
There is no authoritative game-process or battle-start telemetry in the matchmaker:
silent mid-battle disconnects, unreported crashes and completed-room exits are not
guessed from timing or used as evidence.

### Mid-battle aborts and re-entry

The reported December 17 Pacific / December 18 UTC session included five aborts
45-70 seconds into battle. Client-side analysis reported a direct link with
persistently late inputs; this is not proof of high measured RTT, a player at
fault, or an identity mapping for the unnamed cabinet.

The earlier safeguards could miss this pattern:

- `RoomFailSeconds=60` is measured from **room creation**, including loading,
  not from the game's battle start. The repeat-failure bench counts early
  re-entries and judges a common cabinet; it is not pair-specific late-battle
  evidence. Two independent DEAD reporters can also trigger its separate bench.
- First-hand relay DEAD relationships previously used that same fixed 60-second
  retry-credit limit. They now count through the bounded retained-room lifetime,
  just like explicit named failed-battle drops. Only the reporter/target edges
  are recorded, not every pair in the room. Second-hand DEAD gossip does not count.
- Once every local human re-entered, the active room and its seat view were
  removed. A bounded evidence-only copy now survives that removal, using the
  original roster and seat keys for late DEAD, local drop and authorized peer
  drop/result reports. It neither appears as an active room nor releases or
  benches a new search. Its lifetime follows `CurrentRoomMaxAge` (default 1200
  seconds), clamped to 60-1800 seconds, and at most `CurrentRoomMax` (2048)
  retry-snapshotted public rooms are retained.
- Late pair evidence never recovers old battle wait or resets an already active
  search's age, timeout or queue position. Distinct-room deduplication, the
  two-failure/600-second threshold and 1800-second soft avoidance are unchanged.
  A later valid result retracts the provisional failure, even after re-entry.

All humans re-entering, or a failed-battle report with no named dropped seat,
still does **not** identify a bad pair. No all-to-all avoidance is fabricated
from missing results or timing alone; a short successful battle can also end
with all humans searching again. An observed first-hand edge or explicit named
drop is needed. The feature cannot retrospectively recover evidence never sent.

The measured `PingHardCapMs=260` policy is unchanged: only fresh measured peer
RTT samples can defer a normal room, not estimated RTT or frame-lateness/jitter
counts. Custom rooms bypass it, and the 30-second quality fallback bypasses it.
No new RTT/jitter threshold, region ban or permanent pair ban is added.

All state is in-memory and bounded. Pair identities are pseudonymous hashes of
the serving home plus wire pilot claim, independent of node re-registration.
They are not names, public account ratings or claims of intentional misconduct.
Changing serving home or restarting a server does not migrate historical state.

## Federation

Updated peers advertise signed capability `fed-failed-room-retry-v1`.

- A committed host uses the existing signed `/abort` channel for an additive
  `retry` notice naming the exact committed room/offer/tickets, excluded tickets
  and observed seat relationships. `retryRelease` carries the host's existing
  release decision; awarding credit does not itself dissolve an otherwise
  fetched room. Credit-only notices are not ordinary aborts
  and are never sent to older peers that might misinterpret them.
- A home accepts a notice only from the host recorded for that exact committed
  ticket/room/offer. Duplicate evidence is idempotent. Local state decides
  original queue age, exact unit identity and credit limits; the host cannot
  supply an arbitrary wait or bypass local compatibility checks.
- Pair evidence accepted by a home must include one of that ticket's own seats
  and its exact expected identity. The other participant is a bounded assertion
  of the pinned, signed room host, not a public accusation.
- Active avoidance records travel with authenticated home tickets as optional
  `failedPairs` entries (own seat index, pseudonymous other-player key, remaining
  seconds). New hosts honor them, so selecting another host does not immediately
  lose an active cooldown. Inputs and remaining durations are bounded; cached
  tickets refresh this metadata without resetting the search's age.
- Recovered queue wait remains in the existing `waited` field. Optional
  `searchAge` carries the independent fresh search age. Older peers ignore the
  new fields and retain their legacy behavior.

All participating hosts/homes need the update for full guarantees. An old host
cannot produce new retry notices, and an old home/host cannot retain/honor new
pair-avoidance metadata. Existing no-show abort semantics remain compatible.
Late cross-server evidence additionally needs the still-retained committed
offer/receipt (currently five minutes); it is not reconstructed from arbitrary
player reports after that authorization record is gone.

## Limits

This is not a diagnosis of the specific externally hosted reported room: its
private logs were not accessed. No packet loss percentage, single-player blame
or guaranteed next-round match is inferred. No production config, binaries,
services, hooks or player state are changed by submitting this code.
