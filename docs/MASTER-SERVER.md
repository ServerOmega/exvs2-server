# EXVS2 master server (optional)

> **Why join?** Joining the master server lists your server in every Client's server browser, so more players can find
> and join it. Later, linked servers can share queues, which gives you a bigger player pool and faster matches.
> Off by default; your stats stay on your server.

The master server is a small, separate program (`MasterServer/`, executable `Exvs2MasterServer`) that keeps a public
list of matchmaking servers whose operators **chose** to join it. It never runs matches, never stores cards or stats,
and a matchmaking server works exactly as before when it doesn't publish.

| Phase | What | State |
|---|---|---|
| 1 | Opt-in server list: registration + heartbeats, signed per-server keys, public list API + page, operator page; Server-Infinite publisher + Settings/setup; Client "Master list" on the Servers page | **Done** (local branches, not deployed) |
| 2 | Opt-in shared queues across linked servers | Planned |
| 3 | Game-data updates for new game versions (e.g. new suits in `data/gamedata-defaults.json`) | Planned (hook in place) |
| 4 | Auto-update of the host Server-Infinite so host and Client versions stay matched | Planned (hook in place) |

---

## Phase 1 (done)

### Pieces

- **`MasterServer/`** (net9.0, Linux and Windows). ASP.NET minimal API + two static pages.
  - `Protocol/MasterProtocol.cs`: the wire format and request signing. The same file is compiled into Server-Infinite
    (linked in `Server-Infinite.csproj`), so both sides always agree.
  - `Auth/`: `KeyStore` (per-server keys), `SignatureVerifier` + `NonceCache` (signatures, replay protection),
    `TokenBucketLimiter` (rate limits), `OperatorAuth` (operator page login).
  - `Registry/`: `ServerRegistry` (live registrations, staleness, filters), `EndpointRules` (what an endpoint may be),
    `MaintenanceService` (forgets silent servers, checks each endpoint's `/status`).
  - `wwwroot/`: public list (`/`) and operator page (`/operator`).
- **Server-Infinite** (`Server-Infinite/MasterList/`): `MasterPublisher` (background heartbeats), `MasterServerService`
  + `ui/operator/master` (settings, write-only key), `MasterServerPanel.razor` in **Settings** and as setup step
  **6. Master server**. Config section `MasterServer` in `server.json`, **off by default**.
- **Client** (`exvs2-card-server`, branch `feature/master-list`): optional **Master list** section on the Servers page.
  The operator enters a master address (empty = off, the default); the Client fetches that master's list and each row
  has **Add to my list**, which adds it to the normal server list. Nothing is fetched while the address is empty.

### How a server joins

1. The master operator issues a key for the server:
   - CLI on the master: `Exvs2MasterServer keys add "LA matchmaker" --out la.key` (writes `srv-xxxxxxxxxx:<key>` to
     `la.key`, owner-only), or
   - the operator page: **Server keys → Issue key** (the credential is shown once).
2. The server operator opens Server-Infinite **Settings → Master server (optional)** (or setup step 6), pastes the
   master address, the key, and the server's public address (what players add, e.g. `http://your-host:28080`), and
   switches **Publish this server to the master server** on. Turning it on is refused until those three are set.
   The key is stored in `master_server.key` next to the program (owner-only on Linux) and never shown again.
3. Heartbeats start within seconds (no restart). Switching off, or stopping the server, sends a deregister so the
   server leaves the list at once.

### What a heartbeat contains

Totals only: name (PublicName or ServerName), region, description, public endpoint, server version, game version,
online / searching / in-match / matches counts (from `/status`), the relay hub's **public, switched-on** LMs (id, name,
seat count; private LMs and join codes are never sent; can be turned off with `ShareLms`), the `Listed` flag and the
phase-2 `SharedQueues` hint. No cards, player names, access codes, serials, tag secrets or tokens.

### Security

- **Per-server keys, issued by the master operator.** No secrets are in the repo or in `appsettings.json`: keys live
  in `{DataDir}/keys.json` and the operator password hash in `{DataDir}/operator.json`, both written owner-only.
- **Signed requests:** `X-Master-Server`, `X-Master-Timestamp`, `X-Master-Nonce`, `X-Master-Signature` =
  base64url(HMAC-SHA256(key, `exvs2-master-v1\nMETHOD\npath\ntimestamp\nnonce\nsha256hex(body)`)). The master refuses
  timestamps more than `MaxClockSkewSeconds` (120) away and any reused nonce. A reverse proxy in front of the master
  must not rewrite the path.
- **Disable / remove a key** (operator page or `keys disable <id>`): the server disappears from the list at once and
  its heartbeats get 403.
- **Endpoints:** must be `http(s)://host[:port]` with no path, user, query or fragment. Loopback, LAN, CGNAT,
  link-local and similar addresses are refused unless `AllowPrivateEndpoints` is on (tests / LAN-only masters). Two
  keys can't list the same endpoint. With `VerifyEndpoints` the master GETs `{endpoint}/status` itself (no redirects,
  and with private endpoints off it won't connect to a private address even via DNS) and marks rows **verified**;
  `RequireVerified` lists only verified rows.
- **Rate limits** (token buckets): public list per IP (60/min, burst 30), signed calls per IP (120/min), heartbeats per
  server (12/min, burst 6), failed signatures per IP (10/min, then 429), operator login (5/min). Bodies over
  `MaxBodyBytes` (16 KB) get 413.
- **Operator page:** a browser on the master's own machine (`LoopbackIsOperator`, not via a proxy header) or the
  operator password (`Exvs2MasterServer set-password`, PBKDF2-SHA256). Session cookie is HttpOnly + SameSite=Strict;
  POSTs need the `X-Master-Operator: 1` header. The page never receives a key after it is issued.

### Staleness

Heartbeat every `HeartbeatSeconds` (30; the master tells servers this in each reply). No heartbeat for
`StaleAfterSeconds` (95) = hidden from the list; `ForgetAfterSeconds` (900) = forgotten. Registrations are in memory:
after a master restart, servers re-appear with their next heartbeat.

### Public API

- `GET /api/v1/servers` → `{"service":"exvs2-master","updatedAt","count","servers":[{id,name,region,description,
  endpoint,matchUrl,version,gameVersion,online,searching,inMatch,matches,lms:[{id,name,maxCabs,group}],firstSeen,
  lastSeen,verified}]}`. Filters: `region`, `gameVersion`, `version` (prefix), `q` (name/description/region),
  `regionCode` (exact code, docs/REGIONS.md), `minOnline`, `hasLms=1`, `verified=1`, `sort=players|name|region|newest`, `limit` (≤ 500). CORS `*`, cached
  `ListCacheSeconds`.
- `GET /api/v1/servers/{id}`, `GET /healthz`.
- Signed: `POST /api/v1/heartbeat` (body = heartbeat JSON), `POST /api/v1/deregister`.

### Running the master

```
dotnet publish MasterServer -c Release -r linux-x64 --self-contained false -o /opt/exvs2-master
cd /opt/exvs2-master && ./Exvs2MasterServer            # listens on Kestrel:Endpoints:Http:Url (default :28200)
./Exvs2MasterServer keys add "Server name" --out server.key
./Exvs2MasterServer keys list | keys disable <id> | keys enable <id> | keys remove <id>
./Exvs2MasterServer set-password                         # operator login for remote browsers
```

Put it behind HTTPS (reverse proxy with `TrustForwardedFor: true`) for anything public. Settings: the `Master`
section of `appsettings.json` (see `MasterOptions.cs`).

### Server-Infinite settings (`server.json` → `CardServerConfig.MasterServer`)

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | `false` | Publish to the master. Off = no traffic at all. |
| `Url` | `""` | Master base URL. |
| `KeyFile` | `master_server.key` | Credential file (`serverId:key`), next to the program. |
| `PublicName` | `""` | Name in the list (empty = `ServerName`). |
| `Region`, `Description` | `""` | Shown in the list. |
| `PublicEndpoint` | `""` | Public base URL players add (this server's matchmaker port). |
| `Listed` | `true` | `false` = registered but hidden from the public list. |
| `ShareLms` | `true` | Include public LMs. |
| `SharedQueues` | `false` | Phase 2 hint only; nothing changes yet. |
| `HeartbeatSeconds` / `TimeoutSeconds` | `30` / `10` | The master's requested interval wins. |
| `ShareHub` | `false` | [2026-11-20] Publish the relay hub's address so players can pick its LMs from the list. |
| `HubHost` / `HubPort` | `""` / `48100` | The hub's public address (a name or public IP; private addresses are refused unless the master allows them). |
| `HubKey` | `""` | The hub's key fingerprint (43 characters, printed by the hub at start with `--card-signin`). Needed for `cardSignin`. |

### Tests and end-to-end check

- `Tests/MasterServer.Tests` (58): signing, credentials, key store, replay/clock/disabled/removed keys, endpoint
  rules, registry cleaning, staleness and forgetting, duplicate endpoints, server cap, verification, list filters and
  sorting, token buckets, nonce cache, operator password, and HTTP tests (heartbeat → list → deregister, tampered and
  replayed requests, 403 for disabled keys, expiry, 400/413, per-server and list rate limits, auth-failure throttling,
  operator login + CSRF header + key issue).
- `Tests/Server.Tests` (+23): publisher off/incomplete/signed heartbeat/LMs/switch-off/stop/refusal messages/unreachable
  master, settings service (write-only key file, turn-on validation, bad values), setup step order, benefit text.
- Box e2e (2026-11-19/20): master + two Server-Infinite instances on loopback. A published from `server.json`, B was
  switched on through `ui/operator/master`. Both listed and verified; private LM hidden; filters correct; disabling
  B's key removed it and B showed "disabled"; re-enabling restored it; switching A off removed it at once; killing B
  hid it after `StaleAfterSeconds`.

---

## Phase 2: shared queues (planned)

Goal: servers that opt in (`SharedQueues`) can match players across each other when their own queue is thin.

- **Linking:** the master operator groups keys into "links" (same game version required, same region suggested).
  Only servers in one link share.
- **Model:** one server per link acts as the **queue host** for a mode (chosen by the master, lowest RTT to the most
  players, failover on stale). Other servers forward only *search tickets* (world, mode, class/rank bucket, an opaque
  ticket id; no card data) after their local fill timer, via signed calls through the master or directly between
  linked servers with keys the master hands out. Cabs keep talking to their own server; room creation stays on the
  server whose cab made the room.
- **Stats stay home:** results are saved only on each player's own server (no cross-server writes, no duplicates).
- **Safety:** per-link rate limits; any server can leave instantly; a link is dropped when versions differ.
- **Open questions:** relay/NAT path between cabs of different servers (reuse the LM relay hub?), fairness of the
  host choice, and how cross-server rooms appear in `/players`.

## Phase 3: game-data updates (planned)

- The master publishes a signed **game-data manifest** (version, game version range, sha256 and URL of e.g.
  `gamedata-defaults.json` with new suits). Heartbeat replies already carry `latestGameDataVersion`.
- Server-Infinite and the Client show "game data X is available", download it, verify the signature with a public
  key pinned in the program (not the master's TLS alone), keep a backup and apply only when no cab is running.
- Opt-in per server; manual apply first, automatic later.

## Phase 4: auto-update of Server-Infinite (planned)

- Heartbeat replies already carry `latestServerVersion`; Settings shows "a newer server version is available".
- Next: Stable/Beta channels from GitHub releases (same scheme as the Client's signed, checksummed updater), applied
  only when no match is running, with a way back to the previous version; the master can mark a minimum version for listing so host and Client
  versions stay matched.


## 2026-11-20: region tag and several masters

- Heartbeats may carry `regionCode` (fixed list, docs/REGIONS.md) and `caps` (e.g. `multi-master-v1`). List rows carry
  `regionCode` ("" when not set) and `caps`. Older servers send neither and are listed as before.
- Heartbeats may carry `fedLinks`: the federation ids (`srv1-...`) of the peers the server cross-matches with right now (shared
  queues on both sides, link answering). Two servers count as linked only when **each lists the other**; a one-sided link is not a
  link. Linked servers form connected groups. List rows (and `GET /api/v1/servers/{id}`) then carry
  `"crossMatch": { "group": "<lowest list id in the group, or "" when linked to nothing>", "with": ["<list id>", ...] }`.
  A server that sends no `fedLinks` (older server, relayed row) has no `crossMatch` field: unknown, not "own players only".
  The reply names servers by their list ids only; federation ids and addresses are never added to it (only the opt-in
  `Master:ListFederationIds` adds each row's own `fedId`, for matchmakers that auto-peer from the list; see FEDERATION.md). A federation id claimed
  by two servers is ignored for both.
- Server-Infinite can publish to several masters (`MasterServer.Urls`, docs/FEDERATION.md "F1 as built").
  [2026-11-20] Settings > Master server > "Extra master servers": paste each extra master's address and the key it
  issued (write-only; saved as `master_server.N.key`, owner-only). Removing one deletes its key file; the main key is never touched.

## 2026-11-20: hub address and card sign-in

With `ShareHub` on, heartbeats and list rows carry `hub: {host, port, cardSignin, hubKey}`. The master cleans it like the
other fields: the host must be a name or a public IP (private only with `AllowPrivateEndpoints`), the port 1-65535, and
`cardSignin` is kept only with a valid 43-character `hubKey`. No token, pass, key file or issuer secret is ever in it.
`cardSignin` is true when `HubPass.Enabled` is on and `HubKey` is set.

Card sign-in itself is docs/LM-HUB.md "Card sign-in"; the hub side is the standin's docs/CARD-SIGNIN.md.

## 2026-11-23: masters serve each other's servers (`Master:RelayPeerLists`, default on)

With `Master:GossipPeers` set, each gossip round now also pulls every peer master's public list
(`GET /api/v1/servers`) after its descriptors, and this master serves those servers too, marked
`"relayedBy": "<peer host>"`. A Client on any master then sees every server, also while the master it
heartbeats to is down.

- A relayed row is taken only when the server's own signed descriptor names the same endpoint; its id is the
  server's federation id (`srv1-…`) and its name / versions come from that descriptor (a peer master can't add
  endpoints or rename servers). Counts (online, searching …) are the peer's last numbers.
- It stays listed while the peer saw the server within `StaleAfterSeconds`, or while this master's own `/status`
  check of it (with `VerifyEndpoints`, every 30 s) succeeded within `StaleAfterSeconds`. A dead server drops off
  like a local one. With `VerifyEndpoints` off, relayed rows end `StaleAfterSeconds` after the peer goes down.
- A server registered here wins over a relayed copy (same endpoint). `RequireVerified` applies to relayed rows by
  this master's own check.
- For a full mesh give each master the others in `GossipPeers` (rows also travel one master further).

## 2026-12-06: the combined "All servers" board (`Master:CombinedBoard`, default on)

Design and merge rules: docs/COMBINED-BOARD.md. In short, every `BoardPullSeconds` (60) the master asks each server it lists
and has verified for its signed board and merges them: one row per player however many servers they played on.

- **Pull.** `GET {endpoint}/fed/v1/board?board=class-solo|class-team|mix`, signed like a heartbeat (same per-server key,
  `GET` + path and query + empty body), so only a master the server publishes to can read it. The server answers 404 when
  its `Leaderboard.ShareWithMasters` is off (it is then skipped), 401 for anything unsigned, stale, replayed or signed
  for another path. One server being down or slow never blocks the rest (8 s timeout, 8 MB cap, 4 at a time).
- **Which servers.** Only servers that heartbeat to this master, are listed, have an enabled key and passed the endpoint
  check (`Verified`). Servers relayed from a peer master are not pulled (this master has no key for them); each master
  merges its own servers.
- **Stale feeds.** A server that stops answering keeps its last good board in the merge for `BoardKeepSeconds` (900), then
  it is skipped until it answers again.
- **Serve.** `GET /api/v1/leaderboard/{class-solo|class-team|mix}?limit=` (public, same per-IP limit as the list, CORS `*`,
  `Cache-Control: max-age=30`): `{service:"exvs2-master", board, minMatches, ranked, updatedUtc, rows[], showProvisional,
  provisionalCount, provisional[], servers:{listed, answered, skipped[names]}}`. A row is `{rank, name (null when hidden),
  hidden, classId, grade, rate, wins, losses, matches, winRate, topSuitId}`: no player id, card key or pilot id of any kind.
  503 until the first pass has an answer (the Client then falls back to the servers' own public boards); 404 when off.
- **Settings** (`Master:` section): `CombinedBoard` (true), `BoardPullSeconds` (60), `BoardKeepSeconds` (900),
  `BoardTimeoutMs` (8000), `BoardMaxBytes` (8000000), `BoardMinMatches` (5, applied to the merged totals), `BoardMaxRows`
  (200), `BoardShowProvisional` (true since 2026-12-08, like a matchmaker's own board; was false).
- The pull uses the same address rules as the endpoint check: no redirects, and no private addresses unless
  `AllowPrivateEndpoints`.
