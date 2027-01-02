# EXVS2 federation design (proposal, 2026-11-20)

> **Status:** design only. Nothing in this document beyond the parts marked **[exists]** is built.
> **[exists]** = in code today (local branches, see refs). **[proposed]** = this design.
> No addresses, keys, tokens or secrets appear here; examples use `example.net` and placeholders.

## 1. Goals and hard rules

Goals

- **No single point of failure.** Several masters (seed nodes) that sync with each other; servers publish to more
  than one; the Client merges lists from several sources and keeps a last-known list on disk.
- **Each home server is the authority** for its own players' cards and stats. Federation shares lists, search
  tickets, signed match records and aggregates, never card data.
- **Opt-in at every layer** (listing, peering, shared queues, federated boards), off by default like phase 1.

Hard rules (must hold in every phase, enforced by design and by tests)

| # | Rule | How the design enforces it |
|---|---|---|
| H1 | Switching servers or migrating never resets or duplicates stats or leaderboard entries | One global player id per card; a card has exactly one home at a time; home transfer is a signed, sequenced hand-off with a tombstone on the old home; boards dedupe by global id and keep only the highest transfer sequence |
| H2 | Only a card's owner may edit that card | No federation endpoint writes card data at all. Edits stay on the home server behind the owner's own access check (existing WebUI / Client card auth) |
| H3 | An operator can't edit other servers' players' cards | Follows from H2: a remote server can only send signed match records; the home server decides what to apply, and only to its own cards, from its own cabinet's result |
| H4 | Stats are saved only on each player's home server | **[exists]** each cabinet already reports its own result to its own card server (`SaveVsmOnResult`); the matchmaker never writes cards |

## 2. What exists today

| Piece | State | Where |
|---|---|---|
| Master server: opt-in list, heartbeat every 30 s, hidden after 95 s, forgotten after 900 s, in-memory registry | **[exists]** | `MasterServer/` (commit `8915603`, branch `feature/master-server`) |
| Per-server HMAC-SHA256 keys, `keys.json`, timestamp (±120 s) + nonce replay protection, scheme `exvs2-master-v1` | **[exists]** | `MasterServer/Protocol/MasterProtocol.cs`, `Auth/` |
| Public `GET /api/v1/servers`, `GET /api/v1/servers/{id}`, signed `POST /api/v1/heartbeat`, `POST /api/v1/deregister`, `GET /healthz` | **[exists]** | `MasterServer/Web/MasterApi.cs` |
| Endpoint rules (no private addresses), `/status` verification, token-bucket rate limits, 16 KB body cap, 500 server cap | **[exists]** | `Registry/`, `MasterOptions.cs` |
| Server-Infinite publisher (`CardServerConfig.MasterServer`, off by default), totals only, public LMs only | **[exists]** | `Server-Infinite/MasterList/` |
| Heartbeat reply hooks `latestServerVersion`, `latestGameDataVersion`; `sharedQueues` hint | **[exists]** (hooks only) | `MasterProtocol.cs` |
| Client "Master list" on the Servers page: one master URL, 15 s cache, 500 rows, 1 MB cap | **[exists]** | `exvs2-card-server` `a5facbb`, `ClientMasterList.cs` |
| Wire pilot id `ServerId * 1_000_000 + localCardId` (ServerId 1..4000) | **[exists]** | `Server-Infinite/Matchmaking/PilotId.cs` |
| Opaque leaderboard card key: HMAC-SHA256(per-server salt, card id), first 16 bytes hex; snapshot boards keyed by server id + card key | **[exists]** | `Leaderboards/LeaderboardIdentity.cs`, `global-leaderboards` |
| `/tag` shared secret (`X-Tag-Secret`) between card servers and one shared matchmaker | **[exists]** | `ONLINE_MATCHMAKING.md` "Security hardening" |
| Connection filter: `anyone` / `wired-or-unknown` / `wired-only`, UDP link probes on 28091, team = worst member | **[exists]** (local, not deployed) | `feature/connection-filter` `7395337` |
| LM relay hub with seat protection, multi-LM catalog | **[exists]** | `docs/LM-HUB.md` |
| Everything below this table | **[proposed]** | this document |

Phase 1 already has the right shape for federation: masters only list, the matchmaker never writes cards, and results
are saved at home. What it lacks is (a) more than one master, (b) public-key identity, (c) server-to-server trust.

## 3. Roles

```mermaid
flowchart LR
  subgraph Seeds["Masters / seed nodes (2+)"]
    M1[Master A]
    M2[Master B]
    M3[Master C]
  end
  M1 <-- "gossip: signed descriptors,\nrevocations, block lists" --> M2
  M2 <--> M3
  M1 <--> M3
  S1[Server-Infinite LA\nmatchmaker + card server] -- "signed heartbeat\n(to 2+ masters)" --> M1
  S1 --> M2
  S2[Server-Infinite FR] --> M2
  S2 --> M3
  S1 <-- "peering: tickets, room offers,\nsigned match records" --> S2
  C1[Client / cab PC\nhome card server] -- "GET lists from 2+ masters\n+ last-known cache" --> M1
  C1 --> M3
  C1 -- "/match, results" --> S1
```

- **Home server**: where a card lives (a Server-Infinite card server, or the all-in-one Client's own card server).
  Sole writer of that card.
- **Matchmaker**: Server-Infinite in `PublicMatchmaker` mode. Cabs call `/match` on it directly **[exists]**.
- **Master / seed**: lists servers, gossips with other masters, never runs matches, never stores cards **[exists]**
  for one master; gossip is **[proposed]**.
- **Peer**: two matchmakers that have each explicitly allowed the other for shared queues **[proposed]**.

## 4. Identity

### 4.1 Server keypair **[proposed]**

- Each server generates a **root identity key** (Ed25519 preferred) on first run, stored owner-only in
  `{DataDir}/identity/root.key` (0600; Windows ACL owner-only, same as `SecureFile` **[exists]**).
- The root key signs **operational keys** (rotated every 90 days, overlap 14 days). Day-to-day signing uses the
  operational key; the root key can be kept offline once operational keys exist.
- **Server id** = `srv1-` + base32(sha256(root public key))[0..20], lowercase. Self-certifying: anyone can check that
  a descriptor's key matches its id. Phase-1 ids (`srv-xxxxxxxxxx`) stay valid as aliases (section 11).
- Algorithms: `ed25519` (preferred; needs a vetted library such as NSec/libsodium or BouncyCastle, because the .NET
  BCL has no Ed25519) or `es256` (ECDSA P-256, in the BCL, for a no-dependency build). The `alg` field makes either
  valid; verifiers must accept both.
- Optional **recovery key**: a second keypair whose public half is in the descriptor, kept offline, that can sign a
  root rotation if the root key is lost.

### 4.2 Server descriptor (self-signed) **[proposed]**

```json
{
  "type": "exvs2.descriptor",
  "v": 1,
  "serverId": "srv1-abcd...",
  "seq": 42,
  "issuedAt": "2026-11-20T09:00:00Z",
  "rootKey":   {"alg": "ed25519", "pub": "<base64url>"},
  "recoveryKey": {"alg": "ed25519", "pub": "<base64url>"},
  "keys": [{"kid": "op-2026q4", "alg": "ed25519", "pub": "<base64url>",
            "notBefore": "2026-10-01T00:00:00Z", "notAfter": "2027-01-14T00:00:00Z",
            "rootSig": "<base64url>"}],
  "name": "Example LA", "region": "US-West", "description": "",
  "endpoint": "https://mm.example.net:28080",
  "version": "0.8.0+abc1234", "gameVersion": "IB-1.13-b106547",
  "wireBlock": 17,
  "caps": ["list-v1", "fed-sign-v1", "queues-v1", "records-v1", "boards-v1"],
  "policy": {"listed": true, "sharedQueues": false, "boards": true},
  "aliases": ["srv-0123456789"],
  "sig": "<base64url by root key over JCS-canonical JSON without sig>"
}
```

- Canonical form: RFC 8785 (JCS) JSON, `sig` field removed, UTF-8. Every signed object in this document uses the same rule.
- `seq` increases on every change. A receiver keeps the highest `seq` per `serverId` and ignores lower ones, so a
  master cannot roll a server back to an old endpoint.

### 4.3 Signed requests v2 **[proposed]**

Same layout as phase 1 (so `NonceCache`, skew check and rate limits are reused), with a public-key signature:

```
X-Fed-Server:    srv1-abcd...
X-Fed-Key:       op-2026q4
X-Fed-Timestamp: 1763629200
X-Fed-Nonce:     <16-64 chars [A-Za-z0-9_-]>
X-Fed-Signature: base64url(Sign(opKey, "exvs2-fed-v1\n{METHOD}\n{host}\n{path}\n{timestamp}\n{nonce}\n{sha256hex(body)}"))
```

- Adds `host` to the canonical string so a request to one peer can't be replayed at another.
- Verifier rules: known descriptor, key in `keys` and inside its validity window, not revoked, timestamp within
  `MaxClockSkewSeconds` (120), nonce unseen for that server within the skew window.
- Phase-1 `X-Master-*` HMAC requests keep working on masters (section 11).

### 4.4 Rotation and revocation **[proposed]**

```json
{"type": "exvs2.revocation", "v": 1, "serverId": "srv1-abcd...", "kid": "op-2026q4",
 "reason": "compromised", "revokedAt": "2026-11-20T09:00:00Z", "sig": "<root or recovery key>"}
```

- Rotation: publish a new descriptor (`seq+1`) with the new operational key; old key valid until its `notAfter`.
- Revocation: signed by the root (or recovery) key; masters gossip it; receivers reject the key at once and forever.
- Root compromise: recovery key signs a `exvs2.root-rotation` that binds the same `serverId` to a new root. Without a
  recovery key the server must take a new id; its cards keep their global ids via home transfer (section 7.3).
- Master-side kill switch **[exists]** in spirit: `keys disable` hides a server on that master at once. In federation
  this becomes a per-master block (section 5), not a global delete.

## 5. Trust model **[proposed]**

Three separate decisions, each made by its own operator:

| Decision | Who decides | Default | Effect |
|---|---|---|---|
| Listed on a master | Master operator | Approval required (phase-1 key issue = approval) | Appears in that master's list and its gossip |
| Peering for shared queues | Each server operator, both sides | Off | Tickets and room offers flow only between mutual peers |
| Counted on federated boards | Board aggregator operator (any master or server) | Peers only | Rows from untrusted servers are not ranked |

- **Listing is not trust.** Being on a list lets players find a server. It gives no queue, record or board rights.
- **Allowlist / denylist** per master and per server, by `serverId` (never by IP alone, since IPs change).
- **Block statements** (signed by a master's own key) are gossiped so others can *see* them; each master chooses
  whether to subscribe to another master's blocks. No master can delist a server from another master.

```json
{"type": "exvs2.block", "v": 1, "by": "srv1-master-a...", "target": "srv1-bad...",
 "scope": ["list", "queues", "boards"], "reason": "fake results", "at": "2026-11-20T09:00:00Z",
 "expires": null, "sig": "<base64url>"}
```

- **Defederation** = removing peering (or blocking). Effects: new tickets and offers refused immediately; rooms already
  sent finish normally (rooms are final once sent **[exists]**); records already applied stay applied (H1); the
  defederated server's board rows stop being ranked by that aggregator.
- **Moderation tools** (operator page): issue/disable keys **[exists]**, block/unblock with scope, peer list with
  per-peer counters (tickets, offers, aborts, disputes), dispute queue, export of block statements.

## 6. Cross-server shared queues **[proposed]**

Builds on phase-2 sketch in `MASTER-SERVER.md`. Key constraint from today's code: cabs poll only their own
matchmaker via `/match`, and **a room is final once sent**, so a cross-server room must be fully agreed before any
cab sees it.

### 6.1 Model

- Peers in a **link** (same `gameVersion`, compatible `queues-v1`) elect a **queue host per world/mode**: lowest
  `hostScore` = median RTT to peers' searching players, tie-break by lowest `serverId`. Re-elected when the host is
  stale (no `queue-state` for 10 s).
- A home matchmaker forwards a **search ticket** only after its local fill timer (local players always matched
  locally first, as today).
- Room host = the queue host. Room delivery = each home matchmaker to its own cabs on their next `CheckMatching` poll.
- Relay / LM: the host picks the LM relay hub listed in both servers' descriptors with public seats, nearest the room's
  median; if none is shared, direct P2P as today **[exists]** (needs reachable UDP).

### 6.2 Messages (`POST /fed/v1/...`, signed v2, peers only)

Ticket (no card data):

```json
{"type": "exvs2.ticket", "v": 1, "ticketId": "<uuid>", "home": "srv1-la...",
 "world": 13, "mode": "class-solo", "size": 1, "classBucket": 3,
 "players": [{"gid": "srv1-la.../3f2a...", "wire": 17000042}],
 "conn": {"effective": "wired", "filter": "wired-only", "verified": true},
 "regionHint": "US-West", "createdAt": "2026-11-20T09:00:00Z", "expiresAt": "2026-11-20T09:00:30Z"}
```

Two-phase room commit (host → each home):

```json
{"type": "exvs2.room-offer", "v": 1, "roomId": "<uuid>", "host": "srv1-fr...",
 "tickets": ["<ticketId>", "..."], "world": 13, "lm": {"hub": "srv1-fr...", "lmId": "public-1"},
 "offerExpiresAt": "<now + 4 s>"}
```

1. `offer` → each home atomically **reserves** its ticket (removes it from local matching) and replies `ack` with its
   players' current peer endpoints (sent only to the host, only for this room).
2. All acks within `offerExpiresAt` → host sends `commit` with the full roster to each home; homes hand the room to
   their cabs on the next poll. Any nack/timeout → host sends `abort`; tickets return to their queues; **no cab ever
   saw a partial room**.
3. Idempotency: `roomId` is the key on every step; a repeated offer/commit/abort gets the same answer.

```mermaid
sequenceDiagram
  participant CabA as Cab (home LA)
  participant LA as LA matchmaker
  participant FR as FR matchmaker (queue host)
  participant CabB as Cab (home FR)
  CabA->>LA: EntryMatching (local fill timer runs)
  LA->>FR: POST /fed/v1/tickets (signed)
  CabB->>FR: EntryMatching
  FR->>LA: POST /fed/v1/rooms/{id}/offer
  LA-->>FR: ack (reserve ticket)
  FR->>LA: POST /fed/v1/rooms/{id}/commit
  CabA->>LA: CheckMatching -> room
  CabB->>FR: CheckMatching -> room
  Note over CabA,CabB: match runs P2P / via LM relay
  CabA->>LA: SaveVsmOnResult (home card server)
  CabB->>FR: SaveVsmOnResult
  FR->>LA: signed match record (roomId)
```

### 6.3 Results and signed match records

- Each cab still saves its own result at home **[exists]**. Federation adds evidence, not writes.
- At commit, the host issues a **match record**; after the match each home adds its own **result claim**:

```json
{"type": "exvs2.match-record", "v": 1, "matchId": "<roomId>", "host": "srv1-fr...",
 "world": 13, "mode": "class-solo", "committedAt": "2026-11-20T09:01:00Z",
 "sides": [{"team": 0, "gids": ["srv1-la.../3f2a..."]}, {"team": 1, "gids": ["srv1-fr.../9b1c..."]}],
 "sig": "<host op key>"}

{"type": "exvs2.result-claim", "v": 1, "matchId": "<roomId>", "home": "srv1-la...",
 "gid": "srv1-la.../3f2a...", "team": 0, "outcome": "win", "savedAt": "2026-11-20T09:05:00Z",
 "sig": "<home op key>"}
```

- **Idempotency:** the home card server stores `(matchId, gid)` as a unique key in a new `FederatedResult` table;
  a duplicate save is a no-op. The existing local save path stays as is; the row links it to the record.
- **Verification:** a result is *federated-verified* when the home holds a valid host record listing that gid, and the
  opposing claims agree (one side `win`, the other `loss`). Unverified results still count on the player's own card
  (home authority), but are **not ranked on federated boards**.
- **Disputes:** both sides claim `win`, or a claim has no record → `disputed`; excluded from federated boards; counted
  per peer; past a threshold (e.g. 5 % of a peer's matches in 24 h) the peer is flagged on the operator page. No
  automatic edits to anyone's card, ever (H2/H3).

## 7. Player identity across servers **[proposed]**

### 7.1 Global id

`gid = {homeServerId}/{cardKey}` where `cardKey` is the **[exists]** opaque leaderboard key
(HMAC-SHA256(per-server salt, local card id), 16 bytes hex). It never contains an access code, chip id or local card id.

### 7.2 Wire ids (in-game `am_id`)

The game needs a 32-bit id; today `ServerId * 1_000_000 + local` with ServerId 1..4000 **[exists]**. Federation:

- `wireBlock` is in the descriptor. Masters check for collisions in gossip; the earlier `firstSeen` keeps the block,
  the later server is told to pick another (Settings shows it).
- The queue host also refuses to combine tickets whose wire ids collide inside one room (falls back to separate rooms),
  so a collision can never put two players on one id in a match.

### 7.3 Home transfer (server switch / migration)

```json
{"type": "exvs2.home-transfer", "v": 1, "gid": "srv1-old.../3f2a...", "transferSeq": 1,
 "from": "srv1-old...", "to": "srv1-new...", "newGid": "srv1-new.../77c0...",
 "statsDigest": "sha256:<hex of exported card bundle>", "at": "2026-11-20T09:00:00Z",
 "ownerProof": "<owner approved on both servers>", "sig": "<old home op key>"}
```

1. Owner starts the move on the **old** home (owner-authenticated, existing card auth); old home exports the full
   card bundle (stats, history, customization) and freezes the card **read-only** with a tombstone pointing to `to`.
2. Owner imports on the **new** home with a one-time transfer code; the new home checks `statsDigest` and creates the
   card with the same stats (no reset), and countersigns.
3. Both homes publish the transfer; board aggregators map `gid → newGid` and keep only the highest `transferSeq`
   (no duplicate rows). A card with a tombstone can't play or earn stats on the old home (no duplicate stats).
4. Aborted transfer (no import in 7 days) → owner can unfreeze on the old home; `transferSeq` still increments, so
   a late import is refused.

Reuses the import lessons from `exvs2-card-server` (`Migration/OldDbImport.cs`): never reset, never duplicate.

### 7.4 Federated leaderboards

- Aggregation of per-server snapshots **[exists]** for one matchmaker (`/tag/leaderboard/submit`), extended to
  signed snapshots sent to (or pulled by) any aggregator from peers:

```json
{"type": "exvs2.board-snapshot", "v": 1, "server": "srv1-la...", "generatedAt": "...", "seq": 812,
 "rows": [{"gid": "srv1-la.../3f2a...", "name": null, "board": "class-solo", "wins": 40, "losses": 12,
           "class": 3, "grade": 2, "rate": 1520, "verifiedMatches": 38, "topSuit": 1021}],
 "sig": "<home op key>"}
```

- One row per `gid` after transfer mapping; ranking uses only `verifiedMatches` by default; `name` stays `null`
  when the player hid it **[exists]** (`leaderboard_hidden.json`).

## 8. Directory: multiple masters and gossip **[proposed]**

- Server-Infinite: `MasterServer.Urls: []` (list; old `Url` still read). Heartbeats go to every master in parallel,
  each with its own phase-1 key or one v2 identity.
- Master peer sync (pull-based anti-entropy every 30 s, signed v2 between masters that peer):
  - `GET /fed/v1/digest` → `{serverId: seq}` map + revocation/block ids.
  - `POST /fed/v1/pull` with the ids it is missing → signed descriptors, revocations, blocks.
  - `GET /fed/v1/liveness?since=` → `{serverId, lastSeen, online, searching, inMatch}` totals.
  A master can only forward what servers signed; it can't invent or alter a descriptor.
- Liveness merge: a server is shown if **any** master saw it within 95 s (same stale rule **[exists]**).
- Client: `masters: []` (3 shipped as defaults plus user-added), parallel fetch with 3 s timeout each, merge by
  `serverId` (aliases mapped), keep highest descriptor `seq` and newest `lastSeen`, sum nothing (totals are per server,
  take the newest). Write `masterlist.cache.json` after each good fetch; on total failure show it with
  "last updated N min ago". Saved servers in the user's own list always work without any master **[exists]**.

## 9. Failure modes

| Failure | What players see | Design response |
|---|---|---|
| One master down | Nothing (other masters answer) | Client multi-source merge; servers heartbeat to all; master returns and refills from heartbeats within one interval **[exists]** + gossip |
| All masters down | Browser shows cached list | `masterlist.cache.json`; saved servers still work; matches unaffected (masters never run games) |
| Peer down before commit | Search continues locally | Offer timeout 4 s → abort; ticket back in home queue |
| Peer down mid-match | Match continues (P2P/LM relay) | Each cab saves at home; claim for the missing side arrives late or never → result stays unverified, never duplicated |
| Queue host down | Slightly longer search | Re-elect after 10 s; homes keep local matching meanwhile |
| Network partition | Two smaller pools | Each side keeps matching locally; no split-brain room because commit needs every home's ack |
| Clock skew | Signed calls refused if > 120 s | Replies carry `serverTime`; Settings warns at 30 s skew; records order by `seq`, not clocks |
| Version mismatch | Not linked | `gameVersion` must match for queues; `caps` negotiation; unknown `v` → ignored, not crashed |
| Master restart | Short gap in its list | In-memory registry **[exists]**; gossip refills peers' data |
| Wire id collision | None | Gossip reassignment + host refuses colliding rooms |

## 10. Connection filter across federation **[proposed on top of exists]**

- Each home probes its own players with its own UDP probe service (28091) **[exists]**; the verdict
  (`wired` / `wifi` / `unknown`) and the player's filter travel in the ticket's `conn` field.
- Host rule is the same as today: both sides' filters must allow the pair; a team counts as its worst member and its
  strictest filter **[exists]** in `Matchmaker.Compatible`.
- Trust: `verified: true` is honoured only from peers whose descriptor has `RequireVerifiedWired` and the probe
  service on (published in `policy`). From other peers, a reported `wired` counts as `unknown`, exactly like an
  unverified local wired today.
- Raw probe data, adapter names, IPs never leave the home server; only the word.

## 11. Security

| Threat | Defence |
|---|---|
| Replay | Timestamp ±120 s + per-server nonce cache **[exists]**; `host` in canonical string; `roomId`/`matchId` idempotency |
| Forged descriptors / tampering | Self-certifying ids; root-signed op keys; `seq` monotonic |
| Sybil servers | Listing needs master approval (key issue) **[exists]**; endpoint verification **[exists]**; peering is manual and mutual, so a Sybil gains no queue or board rights; aggregators rank peers only |
| Spam registrations | Token buckets **[exists]**; `MaxServers` **[exists]**; per-/24 new-identity limit; optional approval queue |
| DoS | Per-peer ticket quota (e.g. 200 live tickets), max 50 outstanding offers per peer, 16 KB bodies **[exists]**, list caching **[exists]** |
| Fake results | Only home writes its own cards; verification needs host record + opposing claim; disputes flagged; aggregators can block a server's rows |
| Key theft | 90-day op keys, revocation gossip, recovery key, owner-only files **[exists]** |
| Peer IP exposure | Peer endpoints only in `ack`/`commit` for one room, between the two homes and host; never in gossip or lists |

## 12. Versioning and compatibility

- Phase-1 servers (HMAC keys, `X-Master-*`) keep publishing; masters accept both schemes indefinitely for listing.
- A phase-1 server can **enroll** a v2 identity by sending its descriptor in a heartbeat signed with its HMAC key
  (`POST /api/v1/enroll`); the master records `aliases` so the Client shows one row.
- `GET /api/v1/servers` keeps its shape **[exists]**; new fields are additive (`serverId`, `descriptorSeq`, `caps`,
  `sources`). Old Clients ignore them.
- New endpoints live under `/fed/v1/`; every object has `type` and `v`. Unknown fields are ignored, unknown `v` refused.
- Old Clients with one master URL keep working; the new Client reads `masters[]` and migrates the old URL into it.

## 13. Privacy

- Shared by default: server totals and public LMs **[exists]**, descriptors, liveness totals.
- Shared only with peers, only when needed: tickets (gid, wire id, class bucket, connection word), room peer endpoints.
- Shared only by opt-in: board rows (name hidden when the player chose) **[exists]**.
- Never shared: access codes, chip ids, local card ids, salts, tag secrets, keys, raw probe data, card contents.

## 14. Phased rollout

**Status 2026-11-20: F1 implemented (branch `feature/region-f1` here; `feature/f1-multimaster` in exvs2-card-server).**
Off by default (`Urls` unset means the old single `Url`; the Client keeps the single master it had). See "F1 as built"
below. **F2 (signed descriptors, peer auth), the gossip part of F3 and a first cut of F5 (shared queues) are built on
`feature/federation-f2f3`**, off by default; see "F2/F3 + shared queues as built" at the end. Not deployed anywhere.

| Milestone | Scope | Tests / simulations | Exit criteria |
|---|---|---|---|
| F0 **[exists]** | Phase 1: one master, HMAC keys, Client one master | 58 master tests, +23 Server tests, box e2e | Done locally |
| F1 | Client multi-master + last-known cache; Server-Infinite `Urls[]` | Unit: merge/dedupe/alias/seq; sim: 3 masters, kill 1 then all | Browser never empty while a cache exists |
| F2 | Server keypairs, descriptors, v2 signatures, enroll, rotation/revocation | Unit: JCS vectors, ed25519 + es256, expired/revoked/downgraded seq, cross-host replay | Phase-1 servers still listed |
| F3 | Master gossip (digest/pull/liveness), block statements | `tools/fed-sim`: 3 masters x 6 servers, partitions, 300 s skew, lost packets | Lists converge < 60 s; forged descriptor never spreads |
| F4 | Global ids, wire-block gossip, signed board snapshots, aggregation | Unit: transfer mapping, no duplicate rows; collision reassignment | One row per player across 2 aggregators |
| F5 | Shared queues: peering, tickets, 2-phase offers, host election | fed-sim with fake cabs (reuse loadtest/connfilter-sim): kill host mid-offer, drop acks, 1000 rooms -> 0 partial rooms | 0 partial rooms, 0 double reservations |
| F6 | Match records, claims, verification, disputes | Duplicate saves, missing side, both-win, replayed record | 0 duplicate results; disputes flagged |
| F7 | Home transfer with tombstone | Interrupted transfer, double import, late import, stats digest mismatch | Stats identical before/after; never two live homes |
| F8 | Live pilot LA <-> France (with operator OK and idle cabs) | Real cabs, both sides | One week, no stat anomalies |

Each milestone ships off by default, behind its own setting, with its own operator-page switch.


## F1 as built (2026-11-20)

Server-Infinite:
- `MasterServer.Urls: []` and `MasterServer.KeyFiles: []`. Targets are the old `Url` (with `KeyFile`) first, then each
  `Urls[i]` with `KeyFiles[i]` (default `master_server.N.key`, N = 2, 3, ...). With no `Url`, the first `Urls` entry keeps
  `KeyFile`. The same master listed twice counts once, up to 5 masters.
- One heartbeat pass sends to every master in parallel, each signed with its own phase-1 key. A master that is down, or
  has no key file, affects only its own row. Removing a master from the list, or a key change, deregisters from it.
  Switching off deregisters from all of them.
- Heartbeats carry `caps: ["multi-master-v1"]` and `regionCode`. The master keeps only known caps.
- The Settings "Master server" panel shows one row per master (state, last OK, error, and the key-file path on
  loopback) when more than one is configured. Extra masters' keys are files next to server.json for now (no paste
  box yet).

Client (exvs2-card-server `ClientMasterList`):
- `data/master_list.json` gets `masters: []`. An old file with a single `url` is migrated to `masters: [url]` on first
  read and keeps working.
- Each master is fetched in parallel with a 3 s timeout. Rows are merged by **matchUrl** (normalised: lowercase host,
  default port 28090, path `/match`), because phase-1 ids are per master. The `id` values seen across masters become
  `aliases`. The kept row is the one with the highest `seq` (F2 descriptors; 0 when absent), then the newest
  `lastSeen`. Totals are never summed. `sources` lists how many masters returned the row.
- `data/masterlist.cache.json` is written after every fetch where at least one master answered. When every master
  fails, the cache is served with `stale: true` and `cachedAt`, and the page says "Master list offline: showing the
  list from N min ago". It is never empty while a cache exists.
- F3 (master-to-master gossip) is not part of F1.


## F2/F3 + shared queues as built (2026-11-20, branch `feature/federation-f2f3`)

Not deployed. Everything below is off unless `Federation.Enabled` (identity + signed peer API) and
`Federation.SharedQueues` (cross-server matchmaking) are set. Old servers and old Clients see no change.

### Identity and descriptors (F2)
- Each server makes an **ES256** key on first start (`Federation.IdentityKeyFile`, default
  `Data/federation/identity.key`, owner-only). The server id is `srv1-` + base32 of the SHA-256 of the public key
  (first 20 chars). Back the key up: a new key is a new server.
- The self-signed descriptor (`type exvs2.descriptor`, id, name, public key, `PublicUrl`, region, wire block, caps,
  `seq`, issued/expires) is served at `GET /fed/v1/descriptor` and sent with every master heartbeat.
  Ed25519 (section 4.1) is not used yet: .NET has no built-in Ed25519. The canonical JSON is "sorted keys, no
  whitespace", not full JCS (fine because both sides are this code).
- Caps: `fed-sign-v1` (has an identity), `fed-queues-v1` (shared queues on). Masters keep only known caps.

### Masters (F3 gossip)
- A master verifies the descriptor in a heartbeat (signature, id = hash of key, `seq` never goes back, not expired)
  and stores it (`DescriptorStore`: pruned when expired, capped). A forged or downgraded descriptor is refused and
  logged; the phase-1 heartbeat itself still works (an old master simply ignores the field).
- `GET /api/v1/descriptors` lists them. `MasterOptions.GossipPeers` + `GossipEverySeconds` (30): a master pulls the
  other masters' lists and keeps only descriptors that verify, so a forged one never spreads.

### Peering and auth
- `Federation.Peers[]`: `{ ServerId, Url?, Name, Enabled }`. **Both operators must list each other**; the server id
  pins the key. `Url` is optional: empty = take it from the peer's descriptor (asked from the peer, else from the
  masters in `MasterServer.Urls` when `DiscoverViaMasters`). A configured `Url` wins over the descriptor's.
- Every `POST /fed/v1/{tickets,offer,commit,abort,status}` is signed: `X-Fed-Server`, `X-Fed-Audience` (the receiver's
  id), `X-Fed-Timestamp` (skew <= `MaxClockSkewSeconds`), `X-Fed-Nonce` (single use per peer), signature over
  method + audience + path + timestamp + nonce + body hash. Replies are signed over the request nonce, so a reply
  can't be forged or replayed either. Not a peer = 403; bad signature / replay / clock = 401; per-peer token bucket
  (`RequestsPerSecondPerPeer`) = 429.
- `http://` peer URLs are refused unless `AllowHttpPeers` (tests / LAN only).
- Peer descriptors are cached in `PeerCacheFile` (saved atomically when they change, at most every 10 s), so a
  restart with every master down still finds its peers.
- A peer that doesn't answer with a descriptor is retried with backoff (5 s doubling, max 300 s). An old build
  (404, or a 200 that isn't JSON) is marked incompatible and asked again every 300 s. Masters are asked for
  descriptors at most every 30 s and only when a compatible peer is missing one.
- `GET /fed/v1/status` (loopback only): peers, up/down, hop RTT, counters (proposed, committed, aborted, yields,
  home commits, auth failures).

### Cross-server matchmaking (first cut of F5)
- **Local first.** A search is only shared after `CrossServerAfterSeconds` (default **10**) without a local room.
  Keep it below `OnlineMatching.FillAfterSeconds` (default 15) or team-world solos get CPU-filled first; the server
  warns at startup when it isn't.
- **Tickets.** Every `PushIntervalMs` a server sends its waiting searches to each up peer: the original
  EntryMatching (world, players, client), seconds waited, the player's connection word / filter / bars / region /
  never-widen, a hash of the tag code (never the code) and the wire am_id. A peer's tickets vanish after
  `TicketTtlSeconds` without refresh (peer down = its tickets disappear).
- **Who hosts.** Every pair of servers agrees without talking: the **lower server id hosts** rooms between them
  (`MayHostWith`), unless the lower one can't reach the higher one, in which case the higher one may. Duplicate
  races (both try) are settled by a yield rule: the higher id gives way.
- **Two phases.** The host builds a room from its own searches + peer tickets using the normal room rules, then
  sends `offer` to every home (the home reserves its ticket for `ReserveSeconds`; local searches it might match
  meanwhile are held), then `commit`. The home turns the commit into a normal room for its cab. Any refusal or
  timeout = `abort` everywhere; the host's own cabs search on. A home whose reservation runs out asks the host
  `status` (committed/aborted) before releasing. Cross rooms use room ids `0x80000000 | block | seq`.
- **Rules that hold across servers.** Connection filter (both sides must allow the pair), regions and
  same-region-only, widening at the 60/120 s steps (and never-widen), tag pairs (key + hashed code), min bars.
- **Latency for bars.** Pair RTT = player A's probe RTT to its server + the measured server-to-server hop + player
  B's RTT to its server. Bars use the player thresholds doubled (80/160/260/400 ms) because it's a two-player
  path. `MaxCrossPairRttMs` (0 = off) is an extra cap dropped at the last widening step.
- **Node ids.** With shared queues on, `NodeIdRanges` (default true) hands out cab node ids from
  `1000 + (block % 2000) * 1,000,000` so two cabs in one cross room never share a node id (ids stay below 2^31).
  **Check a real cab with a large node id before enabling on live cabs.**
- **Anti-impersonation.** A peer's ticket is refused if any am_id is 0, inside our own wire block, or inside
  another peer's block. am_ids from other blocks are allowed (a public matchmaker serves AIO cards). If the same
  am_id is already searching locally, the ticket is skipped.
- **Stats stay home.** The host never writes cards. Each home saves its own player's result exactly as for a local
  room (same am_id, same board row), so there are no duplicate or reset leaderboard rows. The host keeps a signed
  match record (in memory only, for now).

### Tests and simulation
- `Tests/Matchmaking.Tests/FederationTests.cs`: in-process multi-server harness (fake transport with delay / down
  peers): signing, replay, spoofing, singles, tag pairs, filters, bars, regions, widening, races, host / home dying
  at each phase, old peers, many players.
- `Tests/MasterServer.Tests/DescriptorTests.cs`: descriptors in heartbeats, forged / downgraded refused, store
  prune / cap, gossip.
- `tools/federation-sim`: real processes on the box: masters m1 (new), m0 (old build), m2 (gossips from m1); servers
  LA (NA), FR (EU), SG (AS) plus OLD (the F1 build), linked through delay proxies (LA-FR 75 ms each way, LA-SG 85,
  FR-SG 80). Fake cabs do presence + probe echo + Issue/Entry/Check/Cancel. Scenarios: topology, singles,
  localfirst, tag, filters, bars, regions, oldclient, oldserver, peerdrop (home killed at offer / at commit),
  masterdown (all masters down + restart from peer cache), race, load (~170 cabs, a master killed mid-run). Run:
  `dotnet tools/federation-sim/bin/Release/net9.0/federation-sim.dll` (uses `/workspace/build/fed-sim/*` builds;
  widen steps 30/60 s in the sim to keep it short).

### Known gaps
- No short-handed or CPU-stand-in cross rooms (CPU fill stays local).
- Match records are in memory only; no claims / disputes (F6), no home transfer (F7), no federated boards (F4).
- If the host dies after some homes took the commit, those cabs can start a room whose other side never comes
  (the game's own timeout ends it). No stats are written for a room that never played.
- Peers see each other's players' public IPs (needed for the P2P room).
- Peers are pinned by hand; no enroll / rotation / revocation statements yet (4.4).

## Match log (trust phase T0)

Signed, hash-chained match log on disk plus watch-only result claims and verdicts (agree / mismatch / missing):
see [FEDERATION-MATCHLOG.md](FEDERATION-MATCHLOG.md). Off by default (`Federation.MatchLog.Enabled`).

## Shared custom rooms (2026-11-23, branch `feature/room-federation`)

Custom Match rooms have a home server. Other servers forward room API calls to it over the signed
`POST /fed/v1/rooms`, and they send room searches only to the home (`OnlyTo`), which ingests them for its own open
rooms and always hosts the room match. Closed rooms come back as `roomGone` in the `/tickets` reply. When the home
is down, the search falls back to local matching. Config: `Federation.SharedRooms` (default true). Details,
id layout and failure handling: `docs/ROOM-FEDERATION.md`.


## Cross-home post-battle pair checks (2027-01-02)

Peers advertising `fed-partner-check-v1` accept the signed `POST /fed/v1/partner-check`.
The leader's server uses authenticated recent cross-room seat homes, pilot keys and cabinet serials,
not original teams or card-number blocks, to ask the actual teammate's home for its fresh presence checks.
The initial entry still fails closed; a subsequent game retry may queue the intact duo after the answer.
The original file/netcode/version gate is unchanged, including reported false and missing required values.

Replies contain raw checks, Client version, netcode fingerprint, DLL keys and remaining presence lifetime.
Evidence is scoped to the exact duo and expires at the earlier of 30 seconds or the original presence expiry,
counted from request send time. Queued pairs renew it; a successful reply omitting the card revokes it.
Local fresh presence takes precedence. A responding server never exports another home's cached evidence.
Requests run concurrently across homes, at most 16 bindings per home and once per four seconds per binding.
Recent home snapshots and duo bindings are bounded and retained for at most 20 minutes without activity.

Both participating homes must support the capability. Missing capability, unknown shared-room history or
unreachable home keeps strict entry refused. A third-server room can identify a split-home ticket's partner
as belonging to its leader's home; this remains fail-closed rather than querying arbitrary peers.
Connection preferences still use the existing local/partner-profile path; this change does not replicate them.
On non-strict servers, newly available foreign false checks and incompatible builds now enforce the same
policy as local checks. No Client/hook setting or authentication/integrity exemption is introduced.

## In-store match across peers (2026-11-25)

Opt-in `Federation.SharedInStore` (default off): one shop's cabinets that search in-store on different matchmakers meet in
one room (shop tag = hash of the public IP / shop key, exported at once, only to peers with `fed-instore-v1`, lowest
server id hosts, needs `NodeIdRanges`). Details: [INSTORE-FEDERATION.md](INSTORE-FEDERATION.md).

## Peer refresh after a restart or settings change (2026-11-26)

Before: a server re-read a peer's descriptor only when the copy it held was 30 min old. On 2026-11-26 01:50 PT
SharedInStore was turned on with one restart each (Paris, Taipei, LA): Paris kept LA's and Taipei's old descriptors and
Taipei kept LA's, so they showed 0 and 1 in-store peers until restarted a second time.

Now:
- Every signed request and reply carries `X-Fed-Desc-Seq`, the `seq` of the sender's current descriptor. A peer holding
  a lower `seq` re-reads `GET /fed/v1/descriptor` on its next round. The header is not signed. It can only cause a
  re-read, at most once per 10 s per peer, and the descriptor that comes back must still verify and is never downgraded.
- Peer descriptors loaded from `peers.cache.json` at start-up are re-read on the first round. The cache is only a
  fallback while a peer is unreachable.
- An in-store search (shop tag) from a peer we have as not in-store capable also triggers a re-read.
- Older peers ignore the header. Mixed versions work as before.

Log line: `federation: re-reading <peer>'s descriptor (<why>)`. Tests: `Tests/Matchmaking.Tests/PeerRefreshTests.cs`.
Simulation: `tools/instore-fed-sim` S8 (all off, then on with one restart each in the live order, then a plain restart of the host).

## Auto-pause for peers on another build (2026-12-13)

A peer that is not on the same server build as this one is **paused** until it is, then resumed. Nothing is turned off or on by
hand, and the server that is already up to date is never restarted or reconfigured.

Rule (`FedVersionGate`, judged on every peer descriptor; the descriptor's signed `version` is the server's `BuildInfo.Version`,
"release line + short git commit", e.g. `0.7.0+3271299`):

| Peer reports | Result |
|---|---|
| the same release line and the same commit | peering |
| the same release line, a different commit | **paused** ("not the same build") |
| another release line (older or newer) | **paused** |
| no usable version (an older build) | **paused** |
| the same release line, and a commit unknown on either side (built without git / BUILD_COMMIT) | peering: nothing to compare |
| this server's own version unreadable (hand-made build) | nobody is paused |

Settings (`Federation`):
- `RequireMatchingVersion` (default **true**): off = never pause on version.
- `RequireSameBuild` (default **true**): off = the release line alone decides (any commit of "0.7.0" peers with another).
- `PausedPollSeconds` (default 15): how often a paused peer's public descriptor is read again.

While a peer is paused: no tickets are sent to it (it gets an empty batch) or taken from it (its tickets here are dropped at once),
no offers are made to it, an offer from it is answered "gone", it is left out of cross-server rooms, room federation and the
master's link list. Kept alive: the descriptor poll (a paused peer is read every `PausedPollSeconds`, even while it is down for its
restart, with no back-off), and the peer's own signed calls still reach us (a newer descriptor sequence in one re-reads it at once).

Resume: the first descriptor that shows the same build ends the pause on that very read: the next round sends tickets again. The
descriptor read only changes the state on a successful read, so a peer that is just restarting (down for 30 s) is never paused for it.

Log (once per transition): `federation: peering with <peer> PAUSED: it runs build <x>; this server runs build <y> (not the same build). ...`
and `federation: peering with <peer> RESUMED: it now runs <v> (this server runs <v>)`. A pause read only from the start-up cache is
silent (the cache is re-read on the first round), so a deploy never logs a pause/resume pair for a peer that was already updated.

Operator API (`GET /fed/v1/status`, loopback only): per peer `paused`, `pauseReason`, `pausedSince`, `reachable`
(its descriptor answered lately), `version`; at the top `version`, `requireMatchingVersion`, `requireSameBuild`, `pausedPeers`.
A paused peer also has `compatible: false` and `incompatible: "paused: ..."`.

Rolling deploys: deploy every server from the same merge. During the gap the servers on the older build are paused (and pause the
others, as they run the same rule), and each resumes within one poll after its own restart. A server that predates this change does
not pause anyone, but the updated servers still pause it. Tests: `Tests/Matchmaking.Tests/FederationVersionGateTests.cs`.


## Auto peering from a master list (opt-in, 2026-12-13)

Off by default. With it on, servers that are listed on the same trusted master list peer with each other (and, if
chosen, share friends) as soon as they appear on that list, without editing `Federation.Peers` or restarting.
No master URL, server address or location is built in: each operator lists the masters they trust.

```json
"Federation": {
  "Enabled": true,
  "SharedQueues": true,
  "MasterListPeers": {
    "Enabled": false,
    "ShareFriends": false,
    "Urls": [],
    "PollSeconds": 60,
    "AllowHttp": false,
    "RequireVerified": true,
    "RequireSameHost": true,
    "IncludeRelayed": false,
    "ExcludeServerIds": [],
    "MaxPeers": 64,
    "DropAfterMissedPolls": 2,
    "DropGraceSeconds": 90,
    "TimeoutSeconds": 10
  }
}
```

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | `false` | Auto-peer with the servers on the trusted master lists. Needs `Federation.Enabled`. |
| `ShareFriends` | `false` | Also trust those servers for shared friends (see below). |
| `Urls` | `[]` | Trusted master base URLs. Empty = the masters in `MasterServer.Url` / `Urls`. |
| `PollSeconds` | `60` | How often the lists are read (15 to 3600). |
| `AllowHttp` | `false` | Allow `http://` master URLs (tests / private LAN). Otherwise https only, no credentials or query. |
| `RequireVerified` | `true` | Only rows the master itself verified (it reached the server's `/status`). |
| `RequireSameHost` | `true` | The peer's signed descriptor endpoint must be on the host its list row gives. |
| `IncludeRelayed` | `false` | Also use rows a master relayed from another master. |
| `ExcludeServerIds` | `[]` | Never auto-peer with these federation ids (`srv1-...`) or master-list ids. |
| `MaxPeers` | `64` | Most auto peers at once. |
| `DropAfterMissedPolls` | `2` | Good polls in a row a peer must be missing from before it is dropped. |
| `DropGraceSeconds` | `90` | ...and it must have been missing at least this long. A server that restarts deregisters from the list while it is down, so a restart (or two in a row) never drops a peer; 0 = the poll count alone. |

How it works:

1. The master operator opts in with `Master:ListFederationIds = true` (off by default). Then each list row carries
   `fedId`: the federation id of the server's own self-signed descriptor (sent in its heartbeat). The id is the hash
   of the server's public key, so it pins the key. Without it the list has no federation ids and nothing is auto-peered.
   `fedLinks` (who links with whom) is never listed.
2. Every poll reads `/api/v1/servers` and `/api/v1/descriptors` from each trusted master. A row is used only when it has
   a valid `fedId`, isn't this server (id or `MasterServer.PublicEndpoint`), isn't excluded, and passes the verified /
   relayed checks. A `fedId` claimed by two rows, or listed on two masters with different hosts, is ignored.
3. New servers become live peers at once. A peer is used only after a descriptor that verifies (ES256 signature, id =
   hash of the key, not expired) for exactly the pinned id, with its endpoint on the listed host. After that, the
   descriptor is read again from the peer itself, as for static peers. Cross-server matching still needs both servers
   to have each other (mutual), shared queues on, and the same game version.
4. A server that is missing from `DropAfterMissedPolls` good polls in a row, for at least `DropGraceSeconds`, is dropped (a restarting server leaves the list while it is down and is back after its first heartbeat). A failed poll never drops anyone, and
   neither does a poll where any master failed: the last known peers are kept (and saved in the peer cache, so they
   survive a restart). Transitions are logged once (added, removed, poll failed, works again).
5. Static `Federation.Peers` are never added, changed or removed by this. They are only marked as listed or not.

### Shared friends with master-list peers

With `ShareFriends` on, the friends authority (`Friends.Shared.Mode = "authority"`) accepts `/tag/friends` calls that a
master-list peer signed with its federation key (the same signed-request scheme as peer calls: method, audience =
the authority's federation id, path and query, time, nonce and body hash; replays are refused). Such a gateway acts as a
restricted server-id-0 key, so card proofs, seeded identities and every other shared-friends rule still apply.
`GatewayKeyIds` may then be empty. The trust lasts only while the gateway is on the authority's trusted master list.

A gateway (`Mode = "gateway"`) with `ShareFriends` on and an empty `AuthorityKey` signs its calls this way. The audience is
`Friends.Shared.AuthorityServerId`, or, when that is empty, the one master-list peer whose listed host is
`AuthorityUrl`'s host. `AuthorityUrl` must still be https. Operators still choose the authority. Online enrollment
(`Friends.Shared.Enrollment`) still uses its separately issued gateway keys.
