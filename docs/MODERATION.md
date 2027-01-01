# Moderation

Operators can time a card out, ban a card, or ban an IP address. Each can apply to this server only, or to the master server list, which is shared with the other servers this one trusts. Every ban and timeout has a reason. A timeout also has an end time. Unban, and removing a timeout, are on the same list.

The ban list is in the server web UI at **Moderation** (`/moderation`). The operator web UI shows a sign-in screen first. Opening it on the server's own PC is not enough: every operator page, and every read it uses (including `GET /ui/operator/online`), answers only after an operator password session. That page lists every player currently online (name, pilot ID, the server they are on, and their status), with a search box and a Ban button on each row. Ban asks for a reason and a confirm step. The master server's operator page has the shared ban list and the same sign-in rule. A ban added there is a master-server ban. Player names are not on the master; ban someone who is online from that matchmaker's Moderation page.

## What is stored

`moderation.json` next to the matchmaker (owner-only). The master stores `{DataDir}/bans.json`.

A row keeps the card or address only for the operator who added it. What other servers receive is a hash of that card or address, the reason, the end time for a timeout, and whether the row was removed. Card codes and addresses are not on the public server list.

## How a master-server ban spreads

No single server is the authority.

1. The server that adds the ban is the issuer. A newer sequence from that same issuer replaces the row. Unban and removing a timeout are a newer sequence with the row revoked, or a lift when a different trusted server removes it.
2. Federation peers exchange the list on the signed `POST /fed/v1/bans` call (the same signatures as the other peer calls). A peer's own rows are accepted. A peer may also relay a row whose issuer is a master (`mst-…`), but only when that master signed the row and this server already pinned the master's signing key. It cannot publish a ban as some other matchmaker or master.
3. A matchmaker that publishes to a master also sends its own rows with the heartbeat signature (`POST /api/v1/bans`) and reads `GET /api/v1/bans` from each master it is configured to use. That reply also carries the master's issuer and public signing key (`issuer`, `key`); the matchmaker pins them in `moderation.json`. The master keeps its private signing key in `bans.json` and signs each row it issues (`sig`, ECDSA P-256).
4. Masters in `Master:GossipPeers` pull each other's `GET /api/v1/bans` on the gossip round and merge them. A higher sequence wins. A master ignores a row that claims to be its own.

A server that is not federated and does not publish to a master still enforces bans added on that server.

## How the list stays small

- A timeout that has ended is dropped. One that has already ended when it arrives is not stored.
- A removed row, and a lift that no longer applies, is kept for 30 days so an older copy can't bring it back, then dropped.
- Rows learned from other servers and masters have their own cap of 2000, and one issuer can hold at most 1000 of them. This server's own and local rows have a separate cap of 2000, so other servers can never fill the space an operator needs.

## What the player is told

The cabinet game call stays HTTP 200 with a protobuf body, which is what the cabinet already expects. The Client (exvs2-client) should read the fields below and show `message`. This repository does not change that Client.

### `POST /moderation/v1/check`

JSON body, either field optional: `{"accessCode":"…","pilotId":123}`. The connection's own address is always checked.

On a `PublicMatchmaker` this is the only `/moderation` path the internet may call, and only with POST. The reply is the same as on an Open server: `blocked` plus, when blocked, the error, message, reason, until, scope and kind for that card or address. It does not list other bans, card codes, or addresses. Each source IP has its own rate limit (`Security.ModerationCheckRequestsPerMinute` / `ModerationCheckBurst`, default 600/min, burst 80).

HTTP 200, `Content-Type: application/json`, `Cache-Control: no-store`.

Not blocked:

```json
{"blocked":false}
```

Blocked:

```json
{
  "blocked": true,
  "error": "card_timeout",
  "message": "You are timed out until 2026-12-16 18:00 UTC. Reason: Griefing.",
  "reason": "Griefing.",
  "until": "2026-12-16T18:00:00Z",
  "scope": "local",
  "kind": "card-timeout"
}
```

`error` is one of `card_banned`, `card_timeout`, `ip_banned`, `master_card_banned`, `master_card_timeout`, `master_ip_banned`.

`until` is omitted when the ban has no end. For a timeout, `message` includes the UTC end (`yyyy-MM-dd HH:mm UTC`) and the reason. A master-server ban says "on the master server list" in `message`.

The same response also sets these headers:

| Header | Value |
|---|---|
| `X-Exvs2-Moderation` | the `error` code |
| `X-Exvs2-Moderation-Message` | `message` |
| `X-Exvs2-Moderation-Reason` | `reason` |
| `X-Exvs2-Moderation-Until` | `until`, only when there is an end |
| `X-Exvs2-Moderation-Scope` | `local` or `master` |
| `X-Exvs2-Moderation-Kind` | `card-ban`, `card-timeout`, or `ip-ban` |

### Game protobuf (`POST /`)

When the card or the cabinet's address is blocked, the protobuf `Response` is:

- `error` = `ERR_USER_LOCKED` (4)
- `error_msg` = the same `message`

The headers above are on that HTTP response too.

### Match protobuf (`POST /match` and `POST /mms`)

Entry and the later check are refused:

- `code` = `ERR_MAINTENANCE` (102)

The match protobuf has no message field. The headers above carry `message`, `reason`, and `until`. The Client should prefer the headers, then `POST /moderation/v1/check`, and use `error_msg` on the game reply when it has one.
