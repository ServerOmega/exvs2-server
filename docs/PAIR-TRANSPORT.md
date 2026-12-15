# Queued-pair transport leases

`CardServerConfig.Relay.PairTransportEnabled` defaults to **false**. Enable it only
after installing a Client that consumes the explicit lease authorization and a
hook that enforces grant expiry on **send and receive**, including when the Client
crashes. Counterparts: [ServerOmega/exvs2-client#39](https://github.com/ServerOmega/exvs2-client/pull/39)
and [ServerOmega/exvs2-hook-private#9](https://github.com/ServerOmega/exvs2-hook-private/pull/9)
(hook repository access required).
This changes no matchmaking policy, room UI/history, federation protocol, relay
DATA forwarding setting, port, authentication or card-proof requirement.

## Why a separate authorization

A two-human partner/practice room normally ends when its intact duo queues for
opponents. Removing that room's grant can tear down the hook's still-needed IPv6
practice path. The Tokyo December 15 reproduction (room 1797285053) queued an intact
duo before grant removal, followed by game session errors about five seconds after
the hook cleared its route. The server ignored the first cancel under duo grace;
only a later one-human CPU entry replaced the duo. Its CPU timeout was downstream.
This is a source-backed lifetime diagnosis, not packet-level or gameplay proof.

The old room must still become `inRoom:false`. This feature separately authorizes
the **original pair transport** while exactly those two humans remain queued.
Clients must not infer that permission from `inRoom:false` or `teamUp=paired`.

## Additive wire contract (v1)

The existing authenticated, card-proof-checked `GET /tag/room/{pilotId}` can return:

```json
{
  "inRoom": false,
  "pairTransport": {
    "v": 1,
    "state": "queued",
    "leaseId": "0123456789abcdef0123456789abcdef",
    "roomId": 42,
    "selfSk": "0123456789abcdef",
    "selfPk": "1111111111111111",
    "partnerPk": "2222222222222222",
    "expiresAtUnixMs": 1800000009000,
    "relay": {
      "roomId": 42,
      "sk": "0123456789abcdef",
      "grant": "<server-produced grant with narrowed expires>"
    }
  }
}
```

Values above are synthetic. Optional `lastRoom` issues remain unchanged. The lease
does not recreate a live `room` or top-level `relay`. Existing servers/Clients retain
their cleanup behavior. The standalone `/tag/relay/{pilotId}` is unchanged.

The random 32-hex lease ID is stable for one queue handoff, shared by both seats.
The three keys are the existing original-room seat/pilot keys. Only each caller's
own relay seat key is returned, under the same protection as a live room grant.
The Client must already hold the original grant and original same-side two-human
roster; it validates the issuer, room, self/partner keys and every grant line except
`expires`. It never constructs a grant or rewrites credentials.

## Server lifetime and revocation

- Capture the original locally hosted 5/21/22 partner room under the matchmaker
  lock before clearing its room view. Both local human seats must have fetched
  that room, with no drop/end/failure, and match the incoming queued duo's exact
  pilot, node, serial and normalized cabinet source tuple. Both cards must have
  affirmative live presence. Unknown/error presence fails closed.
- Keep authorization only for that accepted queue `Unit`, not merely two remembered
  names, IDs or a presence status. A partner's matching merged request and an ignored
  old-apply/grace cancel do not revoke an unchanged queued duo.
- Issue at most 30 seconds from the current server clock, so a Client that checks the
  room about every 5 seconds survives a few missed or slow checks. Renewals keep the
  same lease ID, original hub session, slot, key and peer lines. There is no fixed
  overall cap: the lease lasts as long as that queued search and ends when the pair
  matches, cancels, changes partner, cards out, goes stale or times out. It never
  lasts past the original room's relay authorization (the hub's own expiry, checked
  on both the wall clock and the monotonic clock on every renewal).
- A lease captured on an entry is stored for the unit that carries the search, also
  when that entry resumes a cancel-grace search or merges into the partner's entry.
- Serialize only a narrower integer-second `expires`, rounded down and no later
  than the original hub expiry or either lease bound. `expiresAtUnixMs` equals
  that exact grant expiry times 1000. With less than one second remaining, omit
  authorization. No new hub session, port, key or extended hub expiry is created.
- An accepted cancel/drop, solo/CPU/partner/identity replacement, card-out observed
  at authorization, presence failure, new registration, gate refusal, stale/expired
  search, room dead/drop/outcome, disabled feature/hub, or replacement battle room
  stops issuance. A rejected cabinet impersonation cannot revoke a valid duo.
  Registration has no cabinet serial: leases sharing its source are conservatively
  revoked rather than guessing which cabinet restarted.
- A new battle-room grant supersedes this lease normally. Leases are in memory only,
  bounded to 2048 queued units, and never recovered from disk or resurrected from
  an ended room. Federation-held original pair rooms or remote seats are not leased:
  no new cross-home authorization protocol is assumed.

The Client clears on absent/invalid authorization, accepted cancellation or
identity/issuer change, game exit and expiry. A transient failed request may retain
only the short lease already issued, never extend it. Revocation is observed on the
next successful poll or at that short expiry, not guaranteed instantly on an offline
Client. Normal shutdown removes its file; crash safety depends on hook enforcement.

**Security boundary:** narrowed text expiry is cooperative hook enforcement,
not cryptographic attenuation. The original hub session/key still has its own hard
expiry and revocation; an original-key holder is not cryptographically restricted
by the shorter text. This feature does not extend that original authorization.
Keep the flag off with hooks that accept IPv6 after expiry.
