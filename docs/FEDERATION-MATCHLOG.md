# Cross-server match log (federation trust, phase T0)

**Status:** built 2026-11-23, off by default, watch only. Phase T0 of the federation trust design (master-list trust +
signed shared log). Nothing here changes a card, a stat, a leaderboard, a room or anything a Client or cabinet sees.

## What it does

1. **Keeps the signed match records on disk.** The host of a cross-server room already signs an `exvs2.match-record`
   at commit (matchId, host, roomId, world, mode, sides of gids) and each home verifies it. Before T0 they lived in
   memory only (500 max, gone on restart). Now every record built (host) or verified (home) is appended to a local,
   append-only, hash-chained, signed log.
2. **Result claims.** When a cross-server room's result is saved for one of this server's pilots, a signed
   `exvs2.result-claim` is logged: matchId (if known), gid (`homeServerId/pilotId`), outcome (`win` / `loss` /
   `draw` / `abandon`) and a hash of the saved result fields (no names, card ids, access codes or addresses).
   Sources:
   - this server's own card server: `SaveVsmOnResult` queues the claim after the save (never changes the save);
   - card servers on this matchmaker: `POST /tag/result-claim` (same `/tag` secret / per-card-server key rules; a
     restricted key can only claim its own pilots). Body: `{ "pilotId", "roomId", "outcome" | "win", "resultHash"? }`.
     The exvs2-client card server does not send it yet (a later Client change).
   A claim for a room another server hosted is sent to that host (`POST /fed/v1/claim`, signed peer call, retried with
   backoff for the claim window). A host only accepts a peer's claim for that peer's own players, signed by it, for a
   room this host made.
3. **Watch-only verdicts.** The host compares its record with every side's claims and writes one `exvs2.verdict` per
   match into its log:
   - **agree** (`verified`): one team `win`, the other `loss` (or both `draw`), every claim's player is in the record;
   - **mismatch** (`disputed`): both claim the win, both the loss, a team disagrees with itself, a claim for a player
     not in the record, conflicting claims for one player, `abandon`, or a claim for a room with no record;
   - **missing** (`incomplete`): a whole side never claimed within the claim window (default 24 h).
   A verdict is written once all players claimed or when the window ends. Counts only; nothing acts on them.

Same-server matches are not touched at all.

## Where it is on disk

`Data/federation/matchlog/` next to the server (owner-only directory, files mode 0600):

| File | What |
|---|---|
| `matchlog-000000000001.jsonl` … | Segments, one canonical-JSON entry per line, named by their first entry number |
| `matchlog-pruned.json` | Last pruned entry's `{n, hash}` (only after the oldest segment was deleted) |
| `*.corrupt-<unix time>` | A torn last line cut at start-up (crash mid-write), kept for inspection |

Entry: `{type:"exvs2.log-entry", v:1, log:<server id>, n, prev, at, kind, body, sig}`. `sig` = the server's ES256
federation key over the canonical entry without `sig`; entry hash = `sha256:` + hex(sha256(canonical entry with
`sig`)); `prev` = previous entry's hash (all zeros for n = 1). Kinds: `match-record`, `result-claim`, `verdict`.

- **Restarts:** at start the log is replayed: counts, waiting matches, already-written verdicts and unsent claims
  come back. Nothing is written twice.
- **Crash safety:** each entry is flushed to disk. A torn or garbage last line is moved aside; anything else that
  doesn't check out (an edited entry, a missing entry) is left in place and reported by the chain check, never hidden.
- **Size:** about 600 bytes per entry (a 1on1 cross match = record + 2 claims + verdict on the host, record + claim
  on the other home). New segment past `MaxSegmentKb` (8 MiB); the oldest segment beyond `MaxSegments` (32) is
  deleted, so the log never exceeds about 256 MiB. The retained part still verifies from `matchlog-pruned.json`.

## Settings (`CardServerConfig.Federation.MatchLog`, needs `Federation.Enabled`)

| Setting | Default | |
|---|---|---|
| `Enabled` | `false` | Turn the log and the watch on |
| `Directory` | `Data/federation/matchlog` | Relative = next to the server |
| `MaxSegmentKb` | `8192` | Segment size |
| `MaxSegments` | `32` | Segments kept |
| `ClaimWindowHours` | `24` | Wait for claims before "missing" |
| `ForwardClaims` | `true` | Send claims for a peer's rooms to that peer |
| `AcceptCardServerClaims` | `true` | Accept `POST /tag/result-claim` |
| `ServeToPeers` | `true` | Answer peers' signed `POST /fed/v1/log/head` and `/fed/v1/log/entries` (read-only) |

In `server.json`: `"Federation": { …, "MatchLog": { "Enabled": true } }`.

## How the operator sees it

- **Settings page** (operator only): "Cross-server match log (watch only)" shows agree / mismatch / missing / waiting,
  the last 24 h, mismatch reasons, a per-peer table (with mismatch %), the log size, and a **Verify chain** button
  (walks every entry: numbers, links, signatures, head).
- `GET /ui/operator/matchlog[?verify=true]` (operator only) returns the same as JSON.
- `GET /fed/v1/status` (loopback only) has it under `matchLog`.
- Server log: one `matchlog: verdict …` line per match (room id, verdict, reasons; no names).

## Peers

`POST /fed/v1/log/head` → the signed head `{log, n, hash, at, first}`; `POST /fed/v1/log/entries {from, max}` → up to
500 entries / 200 KB. Signed peer calls only (configured peers). Older peers answer "not found": claims for their
rooms are dropped quietly (counted as "unsupported"), nothing else changes. Mirroring and comparing heads is T1.

## Confirmed leaderboard (all cabs confirm, then publish)

Added 2026-11-23. With the match log on, the leaderboard only counts a match once **every human cab in it** has
reported the same result. This matters most for cross-matchmaker rooms, but it is on for local rooms too (see below).

**What a cab's card server sends.** After `SaveVsmOnResult` the card server sends a claim: who it is, the room, the
outcome (`win` / `loss` / `draw` / `abandon`), a result hash and, optionally, the human pilot ids its game reported
(`seen`) and its leaderboard row (`lbKey` + `board`). The in-process card server does this itself. Remote card servers
use `POST /tag/result-claim`, and the Client card server queues and retries it (branch `feature/result-claims`).
The leaderboard row stays on the home matchmaker. It is never written to the shared log or sent to peers.

**Who decides.** For each match, the server that made the room writes one verdict:

- **published**: every human in the signed match record claimed, the claims agree, and every player who finished is
  in every `seen` list that was sent. CPU seats are not in the record and never claim.
- **withheld, mismatch**: a team claims both win and loss, both teams claim a win or both claim a loss, one side
  claims a draw, `seen` is missing a player who played, or a pilot claims who isn't in the record.
- **withheld, missing**: a human cab never claimed within the window.

For a cross-matchmaker room, the host sends its signed verdict to every other home (`POST /fed/v1/verdict`, a signed
peer call). Each home checks that the verdict lists exactly the players in its own copy of the match record. It then
publishes **its own players only**, and only when the verdict's outcome equals what that player's own card server
claimed (otherwise `home-disagrees`). A home that has not been updated yet ignores the call, so it never blocks the
host.

**Abandon rule (disconnects).** A cab that drops (its game saved no win or loss, `SaveFailedBattleLogOn`) claims
`abandon`:

- An abandon agrees with any result. The others are published normally, and the dropped player's row does not move.
- The winner is taken from the cabs that finished. If those claims disagree, the match is still a mismatch.
- If everyone abandoned, the match is a no-contest: verified, with nothing to publish.
- A cab that sends nothing (crash, power cut, a Client without claims) leaves the match **missing → withheld** after
  the window.

**Exactly once.** Each match is published once per player, keyed by (match id + player). A retried save, a claim sent
twice, a host that re-sends its verdict after a restart, a mirror and a server restart all count it once.
Restarts keep the pending claims and decided matches (`leaderboard_confirmed.json`). Card stats are never touched:
the gate only changes what the boards show.

**How the boards are computed.** Card servers still send their usual snapshots, and the stored rows stay raw. A
board shows `min(snapshot, baseline + confirmed)` wins and losses per row.

- The **baseline** is each row's totals at the moment the gate was first switched on, so existing boards look
  exactly the same after deploy.
- Cards first seen after that start at 0 and grow by confirmed matches only.
- While a match is pending for a row, its class, grade, rate and top suit stay at the last clean values.
- Turning the gate off shows the raw rows again, and turning it back on keeps the original baseline.

### Settings (`CardServerConfig.Leaderboard`)

| Setting | Default | |
|---|---|---|
| `RequireAllCabsConfirm` | `true` | Cross-matchmaker matches count only when confirmed |
| `RequireAllCabsConfirmLocal` | `true` | The same for rooms this matchmaker made by itself |
| `ConfirmPendingHours` | `0` | `0` = `Federation.MatchLog.ClaimWindowHours` + 1. How long the home keeps a claim waiting before it is withheld |
| `ConfirmLedgerFile` | `leaderboard_confirmed.json` | Next to `leaderboard.json` |

The gate is active only when `Federation.Enabled`, `Federation.MatchLog.Enabled`, `Leaderboard.Enabled` and
`Leaderboard.AcceptSubmissions` are all on. Otherwise the boards behave as before.

**Why local is on by default.** It keeps every number on a board meaning the same thing ("confirmed by every cab").
Without it, a server could inflate its own players' rows through its own rooms, and those rows sit on the same boards
as the cross-server ones. The cost is that while some cab servers run a Client without claims, their matches
are withheld. Set `RequireAllCabsConfirmLocal=false` to count local rooms on the card server's word, as before.
Local rooms where no cab ever claims (old Clients only) are closed quietly after the window and counted as
`localUnplayed`, with no verdict.

### Operator view

The match log panel shows **Pending / Published / Withheld** chips, the scope (cross, local), withheld reasons
and how many verdicts were sent and received. `GET /ui/operator/matchlog` has the same data under `leaderboard`.

### Deploy requirements

- Update all three matchmakers together. A matchmaker that is not updated still claims and decides, but it ignores
  verdicts, so its own players' cross matches are not gated on its boards.
- Turn on `Federation.MatchLog.Enabled`. Without it the gate is off.
- Keep `leaderboard_confirmed.json`. The deploy tar already skips `leaderboard*.json*`.
- Card servers that run the Client need the `feature/result-claims` build. Until they have it, their matches are
  withheld (or switch local off for the time being).

### 2026-11-23 fed-release changes

- **Only the room's host decides.** A peer verdict counts only from the server that hosted that cross room, only for
  a match id this home has its own record of, and never for a room this matchmaker made itself (lab FV1/FV2).
- **A claim for a player who is not in the match is refused at claim time**: `/tag/result-claim` answers
  `400 not-in-match` (card servers drop a 400), `/fed/v1/claim` refuses it, and it never turns the match into a
  mismatch (lab R3 / PF4). `claimsNotInRecord` counts them.
- **The row is found from the pilot id.** Card server snapshots now carry each card's pilot id (kept on the
  matchmaker, never shown); a claim without `lbKey` (every Client before `feature/result-claims-lbkey`) moves the
  right row, the board comes from the record's world when the claim names none, and the pilot index wins over a
  caller's `lbKey`. Card servers that send neither a pilot id in their snapshot nor an `lbKey` still can't move a row.
- **Records are on disk before the room starts** (host and homes), so a crash right after a commit keeps the match.
- **Local room ids start from a clock seed**, so a restart doesn't reuse ids still inside the claim window.
- **Remote Server-Infinite card servers send no claims yet.** With the gate on, their players' matches stay at the
  baseline (withheld as missing). Only the matchmaker's own in-process card server and Clients claim.

### 2026-11-23 partner verdict (teams from the game's partners)

In class solo the cabs' games formed teams that differed from the matchmaker's planned record in 5 of 8 live
cross-server matches on 2026-11-23, so every such match was withheld as `team-disagrees` although all four cabs agreed.
A result claim may now carry `partner`: the wire pilot id of the human partner the cab's game saved in its result
(`0` = a CPU partner or none). An older card server leaves it out (absent is never read as 0); abandon claims carry none.

The host decides the teams like this:

1. **No claim has `partner`** (all old Clients): the recorded teams, exactly as before.
2. **Every seat claimed, none abandoned, and every claim has `partner`**: the teams are the reported pairs. Each named
   partner must be a player of the record (`partner-not-in-record`), not the claimer (`partner-is-self`), and must
   name the claimer back (`partner-not-mutual`). Pairs may not overlap (`partner-overlapping-pairs`) and every seat
   must land in exactly two teams (`partner-team-count`). Then the usual checks run on those teams: partners share an
   outcome (`team-disagrees`), one side wins and the other loses (`both-win`, `both-loss`, `draw-vs-result`), rosters
   (`roster-disagrees`).
3. **Mixed versions, an abandon, or a missing claim**: the recorded teams decide, but only if every supplied
   partner matches the record (a supplied partner that points elsewhere is `partner-incomplete-record-disagrees`).
   A missing pair is never guessed from who won.

Anything inconsistent stays withheld with its reason. A changed partner for the same seat is `conflicting-claims`; the
same claim retried is a duplicate. Verdicts stay once per match id, so a replay never publishes twice and card stats
are never touched. Old peers verify the signed claim as a whole and ignore `partner`; Paris and Taipei must run this
version before their cabs' partners reach the host.

### Class / grade / rate from confirmed matches (2026-11-24 security audit M2)

Before, wins and losses were capped to baseline + confirmed, but class, grade and rate came straight from the card
server's snapshot, so an edited card could show any rank. With `Leaderboard.RankFromConfirmed` (default true) the
ledger keeps the last accepted class / grade / rate per card board and the confirmed match count at that time. A
card's own numbers are shown when they are no higher than the accepted ones plus, for each confirmed match since,
`RankMaxClassStepsPerMatch` grades (5; class 1 grade 10 = step 1 ... class 4 grade 1 = step 40) and
`RankMaxRatePerMatch` rate (100). Drops show at once. A card that doesn't report a class keeps its accepted rank.
Cards already on the boards keep what they show today (grandfathered); a card new to the boards starts at class 1,
lowest grade, `RankStartRate` (1500) and climbs with confirmed matches. The ledger is per (card server id, card key,
board), the same on every card server, so switching servers never changes it or makes a second row.
`"RankFromConfirmed": false` in the `Leaderboard` block restores the card's own numbers.

## Tests

`Tests/Matchmaking.Tests/FedMatchLogTests.cs` (chain, restart, tamper, torn tail, rotation, verdicts),
`FedMatchLogFederationTests.cs` (two servers: claims, forwarding, restarts, forged claims, pulling a peer's log) and
`Tests/Server.Tests/FedMatchLogSaveTests.cs` (the database is identical with the watch on and off; `/tag/result-claim`).
Confirmed leaderboard: `Tests/Matchmaking.Tests/ConfirmedLeaderboardTests.cs` (all four agree, missing, disagreeing,
roster, CPU seats, abandon, restart, existing boards unchanged), `ConfirmedLeaderboardFederationTests.cs` (two
matchmakers: verdict to the other home, missing, disagree, host restart re-send, forged or lying verdicts, an old peer)
and the confirmed-leaderboard cases in `FedMatchLogSaveTests.cs`.
