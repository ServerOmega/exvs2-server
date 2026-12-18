# Regroup split fixed partners (experimental)

This is **on by default** (since 2026-12-17) and can be turned off with `OnlineMatching.RegroupFixedPartners=false`. It is not a proven gameplay repair.
It reconstructs a matchmaker team from two accepted searches. Synthetic tests
verify the queue, normal federation and serialized reply; they do **not** show
that GAME accepts a CPU-to-human partner replacement after its mediator/session
has already shut down. Keep it off outside an explicitly authorized test.

## Context

The reported fixed-team split follows a pre-battle practice-link error: the game
sets partner-lost and tears down its practice mediator/session, then the former
partners re-enter separately. A hook flag-clear attempt in1.3.15 reportedly
crashed with0xC0000005; the reported unreleased guard808cf85 skips that operation
when the mediator/session is dead. Avoiding that unsafe hook write does not
reconstruct the server team. This is supplied incident context, not a new binary
attestation or a claim that every post-match split has this cause.

The earlier fork74e31ad attempted local reunion but never established cabinet
acceptance. This change reuses its strict prior-roster, single-window and
per-poller apply-counter lessons. It does not resurrect that fork on production
or change the hook, trust model, result claims, proxy or networking.

## Configuration

Under `CardServerConfig.OnlineMatching`:

| Key | Default | Behavior |
|---|---:|---|
| `RegroupFixedPartners` | `true` | On by default: exact fixed-partner reconstruction. Set `false` to turn it off. |
| `FixedRegroupWindowSeconds` | `20` | Window from the **first accepted split re-entry**, clamped0-60s. Retries never reset it. |
| `FixedRegroupHoldSeconds` | `6` | Hold the first partner before ordinary matching, clamped to the smaller of10s and the window. Zero means no extra hold. |

The existing `PairReentryHoldSeconds=6` behavior is unchanged when this feature
is off. While a previous fixed pair's regroup chance is actually eligible, the new one-shot hold controls
it instead of stacking another legacy hold. Once used, canceled, expired or otherwise
unusable, the existing legacy hold applies normally; dictionary membership alone
does not disable it. The normal five-second CPU-partner
timeout is suppressed only while this bounded hold is active.

## Eligibility and intent

- Remember only two humans who entered a room as **one fixed two-human team
  unit**, on the same side: team/TeamUp/ContinuePair entry lineage. Random shuffle
  solos merely assigned to the same side are not fixed partners.
- The prior room may be local or hosted by another federation server. The
  remembered entry is on the home that actually served that fixed team.
- Both later accepted requests must be separate one-human entries, either alone
  or with the game's CPU partner. A request already naming a new human partner
  is explicit new intent and invalidates the previous opportunity. It is never
  overwritten or stolen.
- Registration alone contains no cabinet/pilot identity: another cabinet receiving
  new nodes on the same public IP does not revoke this chance. The later accepted
  entry still has to match the exact original node/pilot/serial/source tuple;
  same-cabinet node changes invalidate it then.
- Preserve the exact prior node epoch, pilot claim, cabinet serial, normalized
  cabinet source, known HTTP source, matching key/world/custom-room/shop scope.
  Re-registration reusing a remembered node, an accepted new-node entry from
  the same cabinet, a different cabinet/player, mode/scope change, incoming
  accepted cancellation or explicit human partner invalidates the opportunity.
- `CancelMatching` carries no human-button reason. An incoming protocol cancel
  is treated conservatively as cancellation even if the game generated it
  automatically; this can suppress regroup rather than guessing consent.
- Prior lineage is bounded by the existing `ContinuePairWindow` (900s).
  Card-out, timeout/staleness, no-show hold, reservation, bench/quarantine,
  netcode/hook/connection incompatibility, block lists and measured ping limits
  cannot be bypassed to manufacture a team.
- Missing/late partner: after the short hold, ordinary matchmaking/human-first
  policy resumes. If both are still unassigned they may reunite inside the same
  fixed window; the first partner is not held for the whole20s. A retry does not
  renew a hold.
- A new reconstruction consumes the prior opportunity. A just-reconstructed
  failed room cannot seed another immediate reconstruction loop. An explicit
  later ordinary fixed team can establish new lineage after its old failed-room
  guard no longer applies.

State is in memory only, bounded by existing last-room limits; no persistent
partner list or automatic user/account consent database is added.

## Matchmaker and federation behavior

When both original partners are eligible, replace their two waits with a normal
all-human team ticket. It carries their current clients/players, unioned block
lists, conservative freshness/timeout, room/shop flags and individual HTTP-source
bindings. Both nodes map to the same unit and same side.

Each cabinet retains its own current apply counter on CheckMatching. A retry of
that same split request resumes the repaired unit, including after assignment;
it cannot silently replace it with a new CPU team. Old-apply cancels are ignored
per requester, while an accepted current-apply cancel ends the repaired queue
even if ordinary TeamUp cancel grace would otherwise swallow it.

Regroup runs **before** the `MinimizeHumanWait` passes. It takes precedence over
putting a recognized fixed partner with strangers or CPUs only for its short
bounded hold; once reformed, the real two-human team participates normally in
human-first full-room matching. No strangers/CPU seats are invented and teams
are not split to fill a room.

The exception to the old still-loading-room guard applies only to the exact
remembered room still attached to that requester, and only while a started regroup
window has not expired. A remembered pairing from up to900 seconds ago cannot
release a different newer four-human room.

Federated opponents work through the existing signed ticket/reserve/commit
flow: an updated serving home exports the reconstructed real team, remote
hosts see that ordinary all-human entry, and the home returns each cabinet's
own apply counter when the room commits. A remotely hosted **previous** room
is also supported. No new federation capability, endpoint, credential or result
trust change is needed.

**Separate-serving-home limit:** the two split requests must arrive on the
same serving home that remembers their prior fixed entry. This does not merge
arbitrary solo tickets from two independent matchmakers or reconstruct after
server/node migration. A server without both prior identities/current requests
fails closed. Cross-home reconstruction would require explicit mutual prior-team
lineage/intent authorization; trusting a nearby foreign pilot ID or an old
room-side assignment would be unsafe. Tests cover prior remote hosting plus
normal federated opponents, not an unimplemented cross-serving-home handoff.

## How to prove the game accepts a repaired roster

Use an **isolated test matchmaker**, not a production rollout, and four
consenting human cabinets (two fixed partners and human opponents). Use a
current stable Client/hook with the unsafe mediator operation guarded. No fake
real-user records, forged results or synthetic saved battles.

1. Establish a normal control: same fixed team/selected mode, one full battle,
   result saved and normal intact continuation with this feature off. Record
   exact server/client versions and each PC's clock offset.
2. With the opt-in flag on only for that isolated server, observe a natural
   real split (or an independently authorized, controlled lab reproduction).
   Confirm the two incoming requests actually became solo/CPU entries.
   Do not inject a network failure or crash into someone else's live match.
3. Confirm the bounded `fixed-regroup: holding` and `reunited` records,
   the original two identities, and normal CheckMatching reply for each cab:
   current own apply counter, identical room ID/roster, both humans same side,
   no CPU or stranger substituted. This is **protocol evidence only**.
4. On **both running games**, verify the human partner is shown/used, partner-lost
   does not send the cab back to solo, and both reach the same four-human battle.
   Preserve existing bounded game/Client/hook logs and a permitted UI observation.
5. Finish the battle and verify both partner-side results plus opponent reports.
   A server room ID or HTTP200 alone is insufficient. Then exercise the next
   normal continuation cycle with no new crash/re-entry loop.
6. Repeat separately with a remote federation host/opponents. The pair still
   enters the same serving home; verify exact signed commit and same per-cab
   apply counters. Add negative controls for explicit cancel, new human partner,
   mode change, missing/late teammate and a repeated failed reconstruction.

**Pass:** original human partners accepted by both games, all four reach and
finish the battle, real results correlate to that room, and subsequent matching
is stable. **Fail/inconclusive:** only server “reunited”, only roster fetch,
one game still shows CPU/partner-lost, no battle start, one-sided result, process
exit, unmatched room IDs or repeat loop.

If GAME rejects the repaired response after mediator/session teardown, a
server-only regroup is not sufficient. Stop the test, disable the experimental
flag and pursue a safe game-side re-entry/recruit transition with the Client/hook
owner rather than deleting error flags or pretending the roster was accepted.
Any local installation or production restart requires separate user approval.
