# Shared friends across independently operated matchmakers

This is opt-in preparation, not a deployment recipe or permission to trust a peer.
Six participating regions can retain separate room/tag matchmakers while routing
their existing `/tag/friends` API to one explicitly chosen friends authority.
The master listing service does not become an owner of cards or friends.

## Compatibility and deliberate limitations

`Friends.Shared.Mode` defaults to `off`. Existing clients, native card-server friends,
local files, authentication, team creation and matchmaking keep their old behavior.
No existing `friends.json` is imported, combined, deleted or overwritten.

In shared mode, proof-capable Clients keep their regional `/tag` URL and key.
Gateways forward the original method, path, query and exact signed JSON bytes,
preserving `X-Pilot-Proof`. Room, name, profile and tag APIs are not repointed.
The existing key/ownership/proof filter runs locally and independently at the authority.

Shared friends requires **one valid card proof for the acting pilot**. Unsigned native
card-server calls fail explicitly instead of writing a separate local friends list.
This phase does not add native card signing or grant gateways permission to assert
arbitrary pilots. Older Clients without proofs cannot participate.

The authority durably binds one card's public-key identity to one uint pilot ID.
The same proven card and same ID can use all six gateways. A different card claiming
an occupied ID is refused; the same card presenting a different ID is refused.
Client pilot IDs are not necessarily `ServerId * 1,000,000 + localCardId`.
Names, hub accounts, first-seen IDs and matching numbers are not identity migration.
No aliases are inferred. **Authenticated identity reconciliation and reviewed
historical data migration are prerequisites to enabling participation.**

Tag teams remain regional. Shared mode does not auto-create teams, expose regional
profile keys, or claim a regional team exists. `deleteTagTeams: true` fails with
`409 friends-tags-local` before changing the friendship. Manage those teams separately.
Existing shared-off behavior is unchanged.

Proof-capable pre.9 Clients can use the existing transport without an auth/signing
change, but their UI treats unknown HTTP errors as temporary outages and promises
automatic tag teams. Use the companion Client change that handles typed friends
errors and capability-aware wording before enabling shared mode for users.

## Explicit configuration

These are configuration fields, not settings applied by this change. There are no
real server addresses, keys or enabled peers in the repository.

| Field under `CardServerConfig.Friends.Shared` | Meaning |
|---|---|
| `Mode` | `off` (default), `gateway`, or `authority` |
| `AuthorityUrl` | Gateway only: explicitly selected HTTPS origin, with no path, query, credentials or fragment |
| `AuthorityKey` | Gateway only: separately issued restricted server-id-0 authority key; secret, excluded from dumps |
| `GatewayKeyIds` | Authority only: allowlist of issued restricted key IDs; empty grants nothing |
| `StateFile` | Authority only: separate durable snapshot, default `shared_friends.json`, never the local `Friends.StateFile` |
| `TimeoutMs` | One gateway attempt, 100..30000 ms, default 5000 |
| `MaxIdentities` | Authority identity cap, 1..200000, default 20000; full returns 503 |
| `MaxLiveProofs` | Durable replay-barrier cap, 1..200000, default 20000; full returns 503, never clears live barriers |
| `AllowHttpLoopback` | Tests only: permit HTTP to a loopback origin; public HTTP remains forbidden |

Select an authority host and owner with participating operators before deployment.
It can be a separate service; it is not automatically whichever server appears first
in a master list. It must not be another gateway. Configure all six participating
gateways explicitly; there is no region discovery, automatic sixth-server enrollment,
or implied federation trust grant.

On the authority, existing `OnlineTag.TagAccess` must support per-key access
(`invite` is suitable for operator-controlled issuance), and `OnlineTag.PilotProof`
must not be `off`. Each gateway needs its own explicitly issued **untrusted,
server-id-0** key on that authority; allow its key ID in `GatewayKeyIds`.
Do not enroll gateways using a shared secret, trusted key, native server prefix, or
the keys of regional Clients. Registration alone does not grant friends access.
The allowlist is checked before a caller can claim or bind a pilot.
Issuance/revocation uses existing operator-owned tag-key tooling; this PR does not
perform it. Review the existing tag-key permissions for that separate service too.

Keep the authority key in protected local configuration or
`CardServerConfig__Friends__Shared__AuthorityKey`, never source control.
Do not reuse `OnlineTag.TagSecret` or add it to the regional secret rotation tracker.
The authority still applies existing source policy and rate limits. Select appropriate
network access deliberately; do not broaden a deployment as part of this PR.

Back up the authority snapshot and tag-key state as one reviewed deployment unit.
Only one process may write an authority snapshot; sharing a JSON path between
processes is not a distributed database. Corrupt or unknown-version authority state
raises an error rather than starting an empty registry.

## API and failure semantics

Existing request, accept, decline, remove, block, unblock, played, list and blocked-ID
request/response shapes are preserved. Pending requests remain pending until the
other authenticated player accepts or independently requests the sender.

Authenticated `GET /tag/friends/capabilities` needs no pilot proof and returns:

```json
{
  "sharedAuthority": true,
  "autoCreateTagTeam": false,
  "deleteTagTeams": false,
  "cardProofRequired": true
}
```

In off mode it reports the corresponding legacy capabilities. A gateway reports its
configured mode locally; this is not an authority health check.

Failures use non-2xx JSON `{ "ok": false, "error": "...", "message": "..." }`.
Important errors include `friends-identity-diverged`, `friends-identity-conflict`,
`friends-proof-required`, `friends-restricted-key-required`, `friends-proof-replayed`,
`friends-tags-local`, `friends-authority-unavailable` and `friends-authority-timeout`.
The existing ownership guard may first return its `pilot-proof-mismatch` or
`pilot-claimed` errors. These are not successful empty lists.
Gateway credential/network refusal is `503 friends-authority-auth`, not a request
to replace the Client's regional key. Authority rate limiting is
`429 friends-authority-busy`, preserving `Retry-After` when supplied.

There is **no automatic mutation retry, replication, merging, durable gateway queue,
or local fallback**. Gateway forwarding is one bounded attempt; redirects are not
followed, request bodies are bounded by the existing proof limit (256 KiB), and
authority responses are capped at 1 MiB. Forwarded requests reaching another gateway
fail with 508 instead of looping.

An authority applies each operation to an isolated in-memory candidate, persists
relationships, card bindings and replay barriers in one flushed atomic replacement,
then publishes it. A storage failure returns 503 without committing the candidate.
Reusing a signed proof is rejected, including after an authority restart.
Replay barriers use the verified card identity and signed nonce, not a mutable
gateway header or a malleable signature's bytes, and persist for the full valid
clock window.

The existing Client has no stable logical mutation ID; a newly signed manual
submission is a **new user intent**, not a proven retry of an earlier operation.
The Client's one clock-correction retry occurs only after proof rejection, before
mutation. After timeout or lost response, refresh the authoritative list before
choosing a new action. Replaying a captured request after remove/block cannot
resurrect the old relationship. This is not a promise of exactly-once delivery for
arbitrary newly signed resubmissions or unsigned native outboxes.

## Rollout boundary

Before any activation: review authority ownership, explicit six-region participation
and key permissions, reconcile authenticated pilot identity collisions, preserve and
review all existing histories (especially pending consent, removals and blocks),
prepare an audited migration/backup and rollback plan, and update Client error/copy
handling. No automatic import is provided: naively unioning pending requests can
fabricate mutual consent and unioning old state can resurrect removed relationships.
Do not enable a new empty authority and call it preservation of existing lists.

Synthetic tests exercise six loopback gateways, card proof/ownership isolation,
request/accept/list, remove/block/unblock, replay after restart, failed commit,
gateway outage/timeout/oversized response, and unchanged shared-off behavior.
Live cards, contacts, operator credentials, deployment and real matching are not
part of this change's validation.
