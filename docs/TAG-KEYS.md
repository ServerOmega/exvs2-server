# Per-card-server keys for `/tag` (2026-11-22)

Friends, custom rooms, partner codes, leaderboards, profiles, presence and the current-room view all live on the
matchmaker's `/tag` API. Until now every card server had to paste the matchmaker's one shared secret
(`OnlineTag.TagSecret`). Per-card-server keys make that optional: a card server asks the matchmaker for **its own key**,
saves it out of sight, and sends it in the same `X-Tag-Secret` header. Plain matching (`/match`, `/mms`) never needed
either and is unchanged.

## Choosing who may get a key: `OnlineTag.TagAccess`

| Value | Who gets a key | Use it for |
|---|---|---|
| `legacy-only` | Nobody. Only the shared secret works (or LAN without one). | The default when the setting is missing, so an existing `server.json` behaves exactly as before. |
| `open` | Any card server that asks. | A public matchmaker. Recommended for a new install (the shipped `Configurations/server.json` sets it). |
| `invite` | A card server with an invite code the operator made. | A private / invite-only matchmaker. |

The shared secret keeps working in **every** mode, so existing card servers don't break. In `open` and `invite` modes
`/tag` accepts either the shared secret or a valid, unrevoked key. In `legacy-only` keys are refused (401).

Related settings (all under `CardServerConfig.OnlineTag`):

| Setting | Default | Meaning |
|---|---|---|
| `TagKeyStateFile` | `tag_keys.json` | Key hashes, invite-code hashes and pilot claims. Never plain keys or codes. Written 0600 on Linux. |
| `RegisterPerHour` / `RegisterBurst` | 10 / 3 | Registrations per source IP (POST `/tag/keys/register`). Over it: 429, `Retry-After: 600`. |
| `MaxKeys` | 2000 | Most keys handed out (revoked ones count until reset). Over it: 507 `full`. |
| `PilotClaimIdleDays` | 30 | See "A key only acts for its own players" (0 = a claim never expires). |
| `InviteDefaultUses` / `InviteDefaultDays` | 1 / 7 | Defaults for a new invite code (0 uses = unlimited, 0 days = never expires). |

## The API (no secret needed for these)

- `GET /tag/keys/info` → `{ "mode": "open" | "invite" | "legacy-only", "version": 1 }`
- `POST /tag/keys/register` with `{ "serverId": 0, "label": "My shop", "invite": "INV-…" (invite mode) }`
  → `200 { "ok": true, "key": "tk1.<id>.<secret>", "keyId": "<id>", "serverId": 0 }`. The key appears in this
  reply only. Errors are `{ "ok": false, "error": …, "message": … }`:
  `invite-required` / `invite-invalid` / `registration-closed` / `revoked` (403), `server-id-taken` (409),
  `bad-request` (400), `full` (507), and 429 from the rate limit.
  - `serverId` is the card server's `OnlineTag.ServerId` (Server-Infinite card servers, 1..4000) or 0 (exvs2-client,
    which has none). A non-zero id is first come, first served; an id already seen on shared-secret calls (from a
    leaderboard snapshot) can only be registered by a caller that also sends the shared secret.
  - Sending your **current key** in `X-Tag-Secret` rotates it (new key, old one stops; no invite needed).
  - Sending the **shared secret** in `X-Tag-Secret` gives a *trusted* key (no invite needed, no pilot checks): the way
    an operator's own card servers move from the shared secret to keys.
- `GET /tag/keys/check` with the key in `X-Tag-Secret` → `{ "state": "valid" | "revoked" | "unknown" | "shared" }`.
  A card server whose `/tag` calls get 401 uses it to decide whether to register again (`unknown`, e.g. after a reset)
  or stop (`revoked`).

- `GET /tag/keys/mine` → `{ "ok": true, "keys": [{ "id", "name", "createdUtc", "lastSeenUtc", "current", "inUse" }], "max": 20 }`
  and `POST /tag/keys/revoke` with `{ "ids": ["<id>", …], "includeInUse": false }` →
  `{ "ok": true, "revoked", "skippedInUse", "skippedCurrent", "notFound", "remaining" }`: **self-service cleanup**, see
  "Players removing their own keys" below.

Every 401 from `/tag` in `open` / `invite` mode carries `X-Tag-Key: missing | unknown | revoked`.

## A key only acts for its own players

With the shared secret, only people the operator trusted could call `/tag`. In `open` mode anyone can get a key, so a
key (unless trusted) may only act for pilots no other card server is using:

- The first key to act for a pilot id (the *acting* player of a call: `pilotId` in the path, or `PilotId`,
  `FromPilotId`, `OwnerPilotId`, `AmId` in the body) claims it. Another key acting for that pilot gets
  `403 { "error": "pilot-claimed" }` with `X-Tag-Key: pilot-claimed` (card servers don't read that as "secret rejected").
  Targets of a call (who you send a friend request **to**, room members, …) are not checked.
- Pilots used through the shared secret are claimed for "legacy" the same way.
- A claim lapses after `PilotClaimIdleDays` without use, when its key is revoked or reset, or when the operator
  releases it (`tag-keys release-pilot <pilotId>`), e.g. after a player moved their card to another card server.
- A keyed leaderboard snapshot must carry the key's own non-zero `serverId` (403 `server-id-mismatch` otherwise), so a
  key can never replace another server's rows.

Card edits are not part of `/tag` at all: they stay on the card's own card server with its existing ownership rules,
and a key never lets anyone edit another player's card. Stats are untouched by keys; switching servers doesn't change
any pilot id.

## The shared secret and card servers with their own key (2026-11-23 fed-release)

Before this, anyone holding the shared `TagSecret` could act for any pilot: claim match results, send invites,
replace a keyed card server's leaderboard rows, and (by marking a pilot "legacy") lock a card server out of its own
players for `PilotClaimIdleDays`. Now, with `OnlineTag.SharedSecretActsForKeyedCardServers = false` (default):

- The shared secret may not act for a **prefixed** pilot (`id >= 1,000,000`) whose server id has its own live key on
  this matchmaker, or that a live key is using. Answer: `403`, `X-Tag-Key: pilot-claimed`, `error: pilot-not-yours`
  (card servers drop it instead of treating it as a bad secret).
- A shared-secret leaderboard snapshot for a server id that has its own key: `403 server-id-has-key`.
- A pilot the shared secret marked "legacy" goes to the key registered for **its own server id** (a card server that
  moves from the shared secret to its own key keeps its players). Other keys still can't take it.
- Everything else is unchanged: a shared-secret card server keeps working for its own (unkeyed) server id and for
  unprefixed pilots.

The compromise: **unprefixed pilots** (`id < 1,000,000`, server id 0 card servers such as the Client) can't be told
apart across card servers, so for them the shared secret still acts for anyone and the old first-use rule stays
(release a stuck one with the operator tools). Full protection needs every card server on its own key and the shared
secret rotated/retired; `true` restores the old rule if a deployed card server needs it during the move.

## Card proof and claim limits (2026-11-24 security audit)

Before this, an `open` key without a server id (exvs2-client) could act for any pilot nobody had used yet, and a
squatter that got there first locked the real player out for `PilotClaimIdleDays`. Now:

- **Card proof** (`OnlineTag.PilotProof`). A Client signs each `/tag` request that acts for one of its cards with
  that card's sign-in key (the P-256 key the hub card sign-in uses, derived from the card, so it is the same on every
  Client). Header `X-Pilot-Proof: v1.{pilot}.{card SPKI}.{unix time}.{nonce}.{signature}` (base64url; several joined
  with `,`), signature ES256 over
  `exvs2-tag-pilot-v1\n{pilot}\n{METHOD}\n{path from /tag}\n{unix time}\n{nonce}\n{sha256 hex of the body}`.
  Clock window `PilotProofMaxSkewSeconds` (300); a nonce works once.
  - `bind` (default): the first valid proof binds the pilot to that card, but only when the caller could act for the
    pilot under the old rules (so a proof never takes over a pilot an older Client is using). After that only that
    card's proof acts for the pilot, through any key, and the pilot's claim moves to the key the card came through
    (a player who moves to another Client keeps playing). Pilots that never sent a proof keep the old rules: older
    Clients and other card servers see no change. A bad proof is refused (`403 pilot-proof-invalid`), never treated
    as "no proof". `MaxPilotsPerCard` (4) caps bindings per card.
  - `require`: also refuse an untrusted key without a server id that acts for a pilot without a proof
    (`403 pilot-proof-required`, header `X-Tag-Key: proof-required`). **Turn this on only once every Client using this
    matchmaker has the update**: set `"PilotProof": "require"` in the `OnlineTag` block of server.json and restart.
  - `off`: ignore proofs and bindings (the behaviour before 2026-11-24).
  - `tag-keys release PILOT` (or the operator API) now also removes the pilot's card binding.
- **Server-id-0 keys stay out of other servers' prefixes** (`ZeroIdKeysStayOutOfServerPrefixes`, default true): a key
  without a server id may not act for a pilot whose prefix is a server id with its own key here or one seen on
  shared-secret calls.
- **Claim caps**: `MaxPilotClaimsPerKey` (500) for untrusted keys without a server id (`403 pilot-limit`);
  `MaxPilotClaims` (200000) overall, idle claims dropped first (`503 pilot-store-full`).
- **Key caps**: `MaxKeysPerSource` (20 live keys per source address; only a salted hash of the address is kept;
  `429 source-full`). When `MaxKeys` is reached, keys without a server id that never acted after registering and are
  older than `PruneUnusedKeysDays` (14) are forgotten to make room.

All of these are `OnlineTag` settings in server.json; 0 turns a cap off.

## Operator tools

Command line (run in the matchmaker's folder; edits `tag_keys.json`, a running server picks it up within ~2 s):

```
Server-Infinite tag-keys mode
Server-Infinite tag-keys list
Server-Infinite tag-keys revoke <keyId>        # blocks it; its server id stays taken until reset
Server-Infinite tag-keys reset <keyId>         # forgets it; that card server can register again
Server-Infinite tag-keys trust <keyId>         # acts like the shared secret (no pilot checks); untrust to undo
Server-Infinite tag-keys release-pilot <pilotId>
Server-Infinite tag-keys invite create [--uses N] [--days D] [--note text]   # prints the code once
Server-Infinite tag-keys invite list
Server-Infinite tag-keys invite revoke <inviteId>
```

On Linux: `dotnet Server-Infinite.dll tag-keys …` or `./Server-Infinite tag-keys …` (add `--file path` for another
state file).

HTTP (operator only, same rule as the other operator pages; LAN-only under `PublicMatchmaker`):
`GET /ui/operator/tag-keys`, `POST /ui/operator/tag-keys/{id}/revoke|reset|trust[?on=false]`,
`POST /ui/operator/tag-keys/pilots/{pilot}/release`, `POST /ui/operator/tag-keys/invites { uses, days, note }`,
`POST /ui/operator/tag-keys/invites/{id}/revoke`. Lists never include keys, codes or hashes.

The shared `OnlineTag.TagSecret` can be rotated from operator Settings (**Generate new secret**) or
`POST /ui/operator/tag-secret/generate`. The new value is returned once for copy or download, written to
`server.json` the same way as a pasted secret, and takes effect immediately (no restart). It is never logged
or shown again. Card servers still using the old shared secret are cut off until they are updated; per-card-server
keys are not affected. If `CardServerConfig__OnlineTag__TagSecret` is set, generation is refused (the environment
variable wins over `server.json`). Previous secrets are not kept for a grace period: `OnlineTag.TagSecrets` is a
per-matchmaker map (so switching servers reuses each stored secret), not a history of old shared secrets.

Open mode can't stop someone from simply registering again after a revoke (they get a new key); the per-IP limit slows
that down. If it becomes a problem, switch to `invite`.

## Logging

Keys and invite codes are never logged. Log lines (`TAG-KEY …`) carry the key id, server id, label and the masked
source address only. The startup line says `OnlineTag TagAccess=… card server keys=N`.

## Federation

Each matchmaker validates only its own keys; keys are not shared between servers. Federation between matchmakers keeps
its own signed peer trust (docs/FEDERATION.md) and is unchanged. A card server that switches to another matchmaker
gets a separate key from it.

## Moving an existing matchmaker to keys

1. Deploy this build with the existing `server.json`: nothing changes (`legacy-only`).
2. Set `"TagAccess": "open"` (or `"invite"`) under `OnlineTag` and restart. Keep `TagSecret` as it is so card servers
   with the pasted secret keep working.
3. Optional, later: once every card server has its own key, remove the shared secret.

## Players removing their own keys (2026-12-13, branch `feat/self-key-revoke`)

Each address may hold `MaxKeysPerSource` live keys (default 20). A Client that starts with an empty data folder registers
a fresh key every time, so test builds and reinstalls can fill the cap and then get `429 source-full`. The Client lists
and removes its own keys itself:

- **Who counts as "own":** a key registered from the caller's address (compared by the same salted hash the cap uses), or
  from the address the caller's own valid `X-Tag-Secret` key was registered from. A caller with no key can still list and
  remove, so a player stuck at `source-full` can clean up. Keys from any other address are invisible and "not found".
- **Never listed or removable:** operator-trusted keys, keys with a server id (card servers), revoked keys.
- **Reply fields:** key id, name (label), created, last seen, `current` (the key presented), `inUse` (seen in the last
  10 minutes). Never a key secret, a hash or an address.
- **Revoke:** up to 100 ids. The presented key itself is never removed (`skippedCurrent`). Keys seen in the last 10
  minutes are skipped (`skippedInUse`) unless `includeInUse` is true. A removed key is forgotten like an operator
  reset: its pilot claims are released and a Client still holding it gets `unknown` and registers a new one.
- **Limits:** both endpoints use the normal per-address `/tag` limiter (`Security.TagRequestsPerMinute`). They do **not**
  use `RegisterPerHour`; only `POST /tag/keys/register` does. Log line: `TAG-KEY self-revoke n=K from a.b.x.x`.
- **Shared addresses (CGNAT, a household, a VPN):** everyone behind one address can see and remove each other's
  Client keys, just as they already share the address's key cap. What limits the harm: in-use keys are skipped by default,
  nothing but a Client key (no operator or card-server key) can be removed, a removed Client re-registers by itself, and
  nobody sees an address or a secret.
- Peered or federated servers are not involved: keys are local to each matchmaker.
