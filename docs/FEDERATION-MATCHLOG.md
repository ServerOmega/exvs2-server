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

## Tests

`Tests/Matchmaking.Tests/FedMatchLogTests.cs` (chain, restart, tamper, torn tail, rotation, verdicts),
`FedMatchLogFederationTests.cs` (two servers: claims, forwarding, restarts, forged claims, pulling a peer's log) and
`Tests/Server.Tests/FedMatchLogSaveTests.cs` (the database is identical with the watch on and off; `/tag/result-claim`).
