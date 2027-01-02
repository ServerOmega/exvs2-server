# Minimize human wait in every mode

`CardServerConfig.OnlineMatching.MinimizeHumanWait` defaults to **true**.
Set it false to retain the previous timing policy. The directly constructed
`Matchmaker` engine defaults off, consistent with other operator-enabled policies.

The motivating report was “only two players online, left waiting/playing CPU after
a completed match.” The requirement also covers four-human shuffle/Mix, Class,
fixed teams, partner recruitment and configured custom/in-store modes:
**if the currently visible eligible humans can make a full room, start that room
instead of waiting for hypothetical better humans or starting CPU fill.**

## Scheduling

Before normal partial-room/CPU decisions, run the existing local and federated
matcher in full-human-only passes:

1. Make normal-policy full-human rooms first, preserving normal quality/FIFO
   preferences when alternatives already fit.
2. Make full-human rooms with soft waits relaxed. Do not wait to widen
   connection/bar/region preferences, wait-relaxed RTT estimates, class/skill bands,
   rematch cooldown or leftover-practice dwell.
3. If necessary, relax soft failed-pair avoidance too, **after searching
   alternatives and serving the fresh-search fallback**. Allow it only when
   either player is strictly overdue for the enabled quality fallback, or
   reaches `FailedPairFallbackSeconds` (clamped to 0-300 seconds). Recovered
   failed-room priority credit does not shorten this wait. A fixed chosen
   team remains intact; player-created rooms retain their exemption.

Full means two humans in an actual 1v1/partner-pair world, or four humans for a
normal battle mode. This does not turn two Mix solos into a two-player battle,
split chosen teammates, invent opponents or replace the game's CPU partner.
Configured class merging must remain enabled and within its maximum distance.
Mode/game keys, tag codes, custom-room membership, shop/site boundaries and team
shape still apply.

No CPU seats are created in these passes. If insufficient hard-compatible humans
are available, the previous CPU-fill, regroup and human-only policies run as
configured. A live full-human room may be decided by another elected host:
do not take its local members for CPU fill while that host's actual joinable
tickets are still live. Expired, reserved, inaccessible, incompatible, benched,
wrong-mode/game or gated tickets do not count as a pending human room.

The new policy exports eligible local tickets immediately instead of waiting the
local-first federation delay, so another home can discover real human candidates.
Normal signed offers/reservations/commits and deterministic host selection are
unchanged. No extra federation wire fields or remote administrative access.
Each relevant home/host must install the change to eliminate its own soft waits.

## Hard boundaries

Still enforced: explicit card/player/location blocks, game/mode/version and
configured class-merge boundaries, netcode/file gates and compatible settings,
hook-lock, source ownership, freshness/no-show hold, real repeat-breaker
bench/quarantine, live ticket TTL, peer compatibility/reachability, existing
reservations and offer-race backoff.

Measured P2P `PingHardCapMs` applies to the human-first passes before 30 s, but
keeps the exemptions from #31: player-created rooms skip it at once, and the
wait fallback skips it after 30 s. A server-RTT estimate and
wait-relaxed ping-aware cap remain soft; they are not a measured P2P failure.
The cab-to-cab limit that follows a player's minimum bars (ONLINE_MATCHMAKING.md
"Max P2P ping follows minimum bars") also applies to the human-first passes, including the relaxed pass, and to every link
of the room ("Ping filters: every link of the room", 2026-12-21); player-created rooms skip it. A refused pre-battle pair
stays apart in every pass for `PreBattleRefusalHoldSeconds` (default 60 s). An unknown cab-to-cab ping holds a limited
room only for `UnknownPingWaitSeconds` (default 10 s); after that a hop estimate or the normal matching rules decide.
The existing remembered “no relay support for this NAT” check is retained in
human-first passes.

**Intentional policy change:** when enough humans are waiting, quality preferences
that would widen on their own schedule are relaxed immediately: wired-first and
plain Wired only, minimum bars (without never-widen), team worst-link preferences,
wait-relaxed RTT estimates and configured network-realm quality filtering. It is
not a promise that a geographically distant or weak link will work. Turn the new
policy off to retain the prior wait behavior.

**Never relaxed by these passes:** "Wired only, no Wi-Fi ever" (`StrictWired`),
"Same region only" (whether or not the player chose never-widen), and for a player
with "Never widen my search" (`NoWiden`) their minimum bars. The relaxed pass
judges each side as if every widening step had passed, so only those preferences
remain (log: `conn-filter (never-widen) ... in human-first`). The same holds for
the 30 s quality fallback and the legacy `WidenAfterSeconds`, locally and
cross-server. Player-created rooms and chosen partners (online tag pair, same-shop
in-store) stay exempt. Until 2026-12-19 the relaxed pass skipped these checks too
(Virginia 03:40 UTC: wired-only/no-Wi-Fi-ever roomed with a Wi-Fi player in the
same millisecond the filter had kept them apart). Until 2026-12-22, "Same region
only" was kept in those passes only when the player had also chosen never-widen.
A side with no region (None, unset, mixed-region team) still counts as any region.

## Timer audit

Defaults below are operator defaults on the base commit; not assertions that
every production host uses the defaults. “Ready room” means a full room of
currently live hard-compatible human entries.

| Timer / gate | Default | With this policy on |
|---|---|---|
| RematchCooldownSeconds | 30s | Ready rematch forms now; no whole-room cooldown wait. |
| FailedPairThreshold / Window / Cooldown / Fallback | 2 rooms /600s /1800s /90s | Healthy alternatives remain immediate. An avoided pair waits strictly past the enabled quality fallback (normally30s), or reaches the fresh90s failed-pair fallback; retry credit cannot bypass it. Evidence lifetimes remain unchanged. |
| ConnectionFilter.WidenSteps / WidenAfterSeconds | 60,120s /0(off) | Ready human room does not wait for widening. |
| ConnectionFilter.QualityFallbackSeconds | 30s | Full-human priority runs immediately, not after30s. Legacy fallback still covers remaining configured paths. |
| PingAwarePairing / MaxWait / relaxation | off /45s /4ms per second, start80ms | Wait-relaxed estimate gate skipped for a ready room; measured 260 ms hard cap applies before 30 s, and is skipped for custom rooms and after the 30 s fallback (#31). |
| PingTiebreakMaxWaitSeconds | 30s | Existing scoring/starvation preference, not an admission timer; unchanged among available rooms. |
| RankedBands (engine) | same level; +1 at15s, +2 at35s, any at60s | Level wait skipped for a ready room; class configuration/mode constraints remain. |
| ClassMergeAfterSeconds / ClassMergeWidenSeconds | 20s /30s | Use configured max distance immediately for a ready room; do not enable disabled merging. |
| SoftAttributeWaitSeconds | 15s | Different soft veteran/win-rate buckets need not wait when humans can complete a room. Normal-policy alternative still preferred. |
| PairPracticeDwellSeconds | 30s | Ready four-human room leaves leftover partner practice immediately. |
| Federation.CrossServerAfterSeconds | 10s | Export/propose/reserve eligible human searches immediately. |
| TeamCrossHoldSeconds | 30s | Soft cross-server team hold does not prevent discovery/formation of a full-human room; actual bench remains. |
| PairReentryHoldSeconds | 6s | Hold applies to one-human+CPU broken-team entries; these cannot qualify for full-human pass. Unchanged when no full human entry exists. |
| SoloPairVsCpuSeconds | 0(off) | Never consulted before a ready full-human room. Remains configured for underfilled queues; does not invent a two-person Mix battle. |
| SoloPairRegroupSeconds / SoloPairReturnWaitSeconds | 75s /270s | Cannot delay a ready full-human room; retained before underfilled CPU fallback. |
| FillAfterSeconds / MaxFillWaitSeconds | 15s /90s | Full room first. Partial/CPU fallback timing unchanged if no full human room exists. |
| InStoreFillAfterSeconds / InStoreMaxFillWaitSeconds | 60s /120s | Same; no bypass of shop/site/room isolation. |
| ContinuePairSeconds / ContinuePairAfterCpuSeconds | 18s /2s | Human opponents first; CPU/cancel fallback only when no full human room is available. |
| PairHoldMaxSeconds / PairCpuFallbackSeconds | 20s /-1(legacy) | Full humans first; no new CPU fill or extension of waiting-only queues. |
| NoCpuPartner / PairNeverCpu / PairPracticeSearch / ShuffleHoldForMerge / ShuffleNextSearchMerge / ShuffleInSessionRecall | true /false /false /true /false /false | Human-only/CPU-shape constraints unchanged. These policies cannot hold a ready full-human room. ShuffleNextSearchMerge and ShuffleInSessionRecall stay off unless an operator turns them on. Mix Match then starts only with 4 humans. |
| CpuPartnerCancelSeconds | 5s | Unchanged invalid/CPU entry recovery; no implicit CPU-to-human partner replacement. |
| TeamUpCancelGraceSeconds | 30s | Unchanged cancellation protection; not a new-room admission delay. |
| PairCancelQuarantineSeconds | 180s | Preserved safety quarantine, not relaxed. |
| BenchSeconds / BenchMaxSeconds / BenchWindowSeconds | 15s /60s /1800s | Real repeated-failure bench preserved locally and on hosts. |
| RoomFailSeconds / DeadWaveSeconds | 60s /4s | Unchanged failure evidence windows, not delays before admission. |
| NoShowSeatSeconds / NoShowRelaySeconds / NoShowJudgeWindowSeconds | 8s /20s /30s | Unchanged failure detection. NoShowHold still requires a poll before the seat can join. |
| NoShowPriorityMaxSeconds; retry credit lifetime/budget | 60s;90s;2 per300s | Unchanged bounded earned-priority credit; no extra credit is fabricated. |
| StaleAfterSeconds / MatchFresh | 20s /derived10s with default3s polls | Preserved ghost prevention; not skipped to fill a room. |
| PollingIntervalSeconds; protocol matching timeout | 3s; request timeout, fallback90s world5/150s recruit and normal entries | Unchanged scheduling cadence/expiry. No promise of zero network/poll latency. |
| Federation reserve / proposal / offer-race backoff | 8s /derived13s (3s offer+4s commit+6s), engine15s /1-3s | Preserved transactional safety. Never count a reserved/nonlive ticket as a free alternative. |
| Federation ticket TTL / peer-down / paused polling | 6s /5s /15s | Preserved liveness/build compatibility; no forced peering. |
| Pair transport lease renewals | 30s, bounded by queued search/original hub grant | Unchanged authorization lifetime; no extension needed to force rooms. |
| RelayUnsupportedRememberSeconds | 900s | Existing relay capability safety check retained for ready-room passes. |

Other timings audited in `Matchmaker*.cs` are observation/cache/retention, not
human-room admission gates: `MatchedKeep=60s`, `EndedKeep=120s`,
`RoomEndTimeoutSeconds=900s`, `PostMatchWindow=1800s`,
`PartnerWaitLogAfter=20s`, `RoomFetchWarnSeconds=10s`,
`CurrentRoomMaxAge=1200s`, `LivePingTtl=5s`,
`PartnerProfileTtl=90s`, `PartnerRoomTtl=30s`, `PartnerAskEvery=4s`,
`PingAwarePeerTtlSeconds=1800s`, `PlayerList.SearchHoldSeconds=60s`,
diagnostic budget windows60s and public status cache (operator-configured).
They remain unchanged. A listed-searching presence hold is not a live joinable
queue entry.

## Tonight's evidence limit

Virginia logs07:41-07:58 UTC Dec17 show a successful Paris-hosted1v1 commit
at07:49:21, a new local search07:54:07, and another entry07:57:33.
Paris was same-build/up/heard/unpaused with one live ticket; Virginia had no
pending offer or local deciding filter/bench/cooldown refusal log.

**Paris is the deciding host.** It is elected by the existing stable server-ID
ordering, and Virginia filters nonhostable tickets before compatibility tests.
Thus Virginia's log cannot identify which Paris-side gate caused this particular
multi-minute wait. Neither a30s cooldown nor a “will widen in120s” ETA is proven.
The PR fixes the demonstrated timer paths without inventing an incident diagnosis
or claiming access to Paris's private logs.

No production deployment, config changes or gameplay proof is included.
