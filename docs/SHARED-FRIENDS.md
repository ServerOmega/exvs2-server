# Shared friends across independently operated matchmakers

This is opt-in preparation, not a deployment recipe or permission to trust a peer.
Six participating regions can retain separate room/tag matchmakers while routing
their existing `/tag/friends` API to one explicitly chosen friends authority.
The master listing service does not become an owner of cards or friends.

## Compatibility and deliberate limitations

`Friends.Shared.Mode` defaults to `off`. Existing clients, native card-server friends,
local files, authentication, team creation and matchmaking keep their old behavior.
No existing `friends.json` is automatically imported, combined, deleted or overwritten.
An explicit offline review/apply tool can prepare a **new** seeded authority artifact below.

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
Optional [approved-gateway online enrollment](FRIENDS-ONLINE-ENROLLMENT.md) avoids
repeated authority seed updates for new players after an operator approves their
exact binding at a narrowly authorized gateway. It is off by default; a first-use
self-signature alone is never enrollment approval.
`RequireSeededIdentities` defaults to true: an unknown card/pilot receives
`403 friends-identity-unseeded`, not a first-use claim, unless the opt-in online
flow supplies an independently approved gateway binding attestation. Reviewed ownership is checked
before the regional-key store can bind or claim the ID, including attempts to squat
an ID through another `/tag` action on the authority. Seeded-only mode rejects
unknown acting IDs on those routes too, so another API cannot squat a future enrollment.
An explicitly configured false retains
the old first-use enrollment behavior for legacy/test setups; it is not suitable
for an unreviewed migration or protection against first-claim squatting.
Friend request/bulk targets must also be enrolled in seeded-only mode; targeting
an unknown numeric ID cannot create a future ambiguous contact or block.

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
| `MaxLiveProofs` | Durable replay-barrier cap, 2..200000, default 20000; full returns 503, never clears live barriers |
| `MaxLiveProofsPerCard` | Live mutation barriers per proven card, 1..10000, default 100; must be below the global cap |
| `AllowHttpLoopback` | Tests only: permit HTTP to a loopback origin; public HTTP remains forbidden |
| `RequireSeededIdentities` | Authority: true by default; only reviewed offline-seeded card/ID pairs can act |
| `ReadCacheSeconds` | Gateway: 0 (off) by default; opt-in outage-only list snapshot lifetime, maximum 300 seconds |
| `ReadCacheEntries` | Gateway: maximum private in-memory snapshots, 1..2000, default 200 |
| `ReadCacheBytes` | Gateway: payload byte budget, 1024..67108864, default 4194304 |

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

**Per-key pilot cap:** existing `OnlineTag.MaxPilotClaimsPerKey` defaults to 500 for
untrusted server-id-0 keys. Check expected pilots per gateway and the separate
`MaxPilotClaims`, `MaxIdentities`, and `MaxPilotsPerCard` limits before enrollment;
a capped key must not be "fixed" by trusting it or assigning a fake native prefix.
The pilot-claim cap applies to first claims; the existing proof-bound card-movement
path can transfer an established claim between keys, so it is not a hard aggregate
card count. Seeding friend ownership does not automatically change any tag-key caps,
keys, prefixes, claims, or proof-binding configuration.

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
or local mutation fallback**. Gateway forwarding is one bounded attempt; redirects are not
followed, request bodies are bounded by the existing proof limit (256 KiB), and
authority responses are capped at 1 MiB. Forwarded requests reaching another gateway
fail with 508 instead of looping.

An authority keeps its working friend graph and identity lookup in memory. An
already-enrolled read queries that graph directly: it does not deserialize/clone
the entire snapshot, append a durable read receipt, or rewrite/fsync the authority
file. Expired pending requests are pruned from the in-memory view; the next mutation
persists the updated graph. Read proofs still pass normal signature/nonce and
ownership checks; a replayed read cannot change consent. Mutations retain durable
replay barriers across restart.

An authority applies each mutation to an isolated in-memory candidate, persists
relationships, card bindings and replay barriers in one flushed atomic replacement,
then publishes it. A storage failure returns 503 without committing the candidate.
Reusing a signed proof is rejected, including after an authority restart.
Replay barriers use the verified card identity and signed nonce, not a mutable
gateway header or a malleable signature's bytes, and persist for the full valid
clock window.
Before allocating a new barrier, the authority checks that card's live barriers
against `MaxLiveProofsPerCard`, returning `503 friends-card-proof-limit` when full.
The cap follows the proven card, not the gateway key; switching gateways does not
reset it. Replayed proofs are still identified as replays, and neither the card
nor global cap evicts a still-valid barrier. Live counts are derived from the durable
barrier journal, so restart does not reset a card's budget. Expired barriers release
space naturally. This bounds one card's share, not Sybil identities or a group of
cards acting together; the global cap, seeded enrollment and existing rate limits
remain in effect. Operators must set the per-card cap below `MaxLiveProofs`.

The existing Client has no stable logical mutation ID; a newly signed manual
submission is a **new user intent**, not a proven retry of an earlier operation.
The Client's one clock-correction retry occurs only after proof rejection, before
mutation. After timeout or lost response, refresh the authoritative list before
choosing a new action. Replaying a captured request after remove/block cannot
resurrect the old relationship. This is not a promise of exactly-once delivery for
arbitrary newly signed resubmissions or unsigned native outboxes.

## Offline reviewed initial seed

The CLI operates on **trusted, frozen local copies**, not remote hosts. It does not
collect contacts or credentials, call operator APIs, or decide which source is
authoritative. Operators must establish provenance and freeze all participating
writers before exporting consistent friends and accepted proof-binding snapshots.
An imported `pilotBindings` entry means an already accepted public-card binding,
not a self-asserted pilot claim; this tool does not reverify historical signatures.
Never manufacture bindings from names, access codes, shared secrets, or first-use
claims. Sources lacking proven identity for either endpoint are reported and refused.

Create a private manifest (paths relative to it), e.g.:

```json
{
  "version": 1,
  "sources": [
    { "friendsFile": "region-a-friends.json", "bindingsFile": "region-a-tag-keys.json" },
    { "friendsFile": "region-b-friends.json", "bindingsFile": "region-b-tag-keys.json" }
  ]
}
```

`friendsFile` is the existing version-1 friends snapshot. `bindingsFile` is a trusted
snapshot with the existing `pilotBindings` object (`pilot ID -> {passId,boundUtc}`).
Private files may be reduced offline to the needed schema by their owner; never
check source exports, reports, contact IDs, keys, or proof-binding hashes into git
or paste them into PRs. Each input is limited to 32 MiB, total 128 MiB / 100 sources.

```text
Server-Infinite friends-import review MANIFEST REPORT
Server-Infinite friends-import apply MANIFEST NEW_STATE REVIEW_SHA256
```

Review writes a **new private conflict report** and prints aggregate counts plus
a SHA-256 fingerprint of the manifest and all input bytes. Apply re-reads those
inputs, requires that fingerprint and zero conflicts, flushes a new seed, then
atomically publishes it with no overwrite. Inputs, existing authority files, and
existing reports cannot be overwritten by these commands. A changed input requires
a new review. The output is not installed or activated by this tool.

Reports distinguish pilot/card collisions, one card with divergent IDs, missing
accepted bindings, conflicting request direction/state, block/link conflicts and
overlapping-owner history disagreements. Entire edge/block sets, including **absent
edges**, must agree when a proven player occurs in multiple regional snapshots:
an old contact cannot silently reappear just because another region still has it.
Reciprocal pending records remain a conflict, never synthesized mutual consent.
Regional tag-team codes are discarded, not transferred to the authority.

Resolve conflicts explicitly in separately reviewed offline source copies using
authenticated ownership and consent/removal evidence, then review again. There is
no force/last-writer-wins switch, silent block override or live import.
The tool cannot infer deletions from regions that
never recorded an identity, nor prove that an operator supplied the latest history.
An absence of reported conflicts is not proof of export authenticity or completeness.
Archive reviewed inputs/report/seed privately with the operators' migration decision.
Only install after a coordinated maintenance cutover and after prior signed requests'
valid clock window has elapsed; initial seeds do not import old replay journals.

### Incremental reviewed identity enrollment

New players do not require reinitializing the authority. Stop its writer and take a
consistent private copy of its **current authority snapshot**, then reference it
with `existingAuthorityFile` in the same manifest. Source friends snapshots must
be empty version-1 graphs (including empty `names`); their `bindingsFile` contains
operator-verified, already accepted bindings for the new players. Review and apply
use the same commands and a new output path:

```json
{
  "version": 1,
  "existingAuthorityFile": "authority-frozen.json",
  "sources": [
    { "friendsFile": "empty-friends.json", "bindingsFile": "new-accepted-bindings.json" }
  ]
}
```

The report includes existing and total identity counts. Apply verifies the reviewed
fingerprint of **both the existing authority and every new input**, refuses pilot/card
rebinding or aliases, and publishes a new artifact with only the nonconflicting
identities added. The exact existing friends payload, names, requests, friendships,
blocks and full replay journal (including still-live barriers) are preserved; no
new regional friends data or region-resolution options are allowed in this mode.
It is not a relationship-history update or an enrollment-by-first-claim API.

The existing authority and its tag-key files are never overwritten by the command.
Keep the authority writer stopped through review, apply and installation; install
the reviewed new artifact using operator-controlled backup/replace procedures and
restart. Do not copy a live snapshot, allow intervening writes, and later install
an older result: the CLI cannot lock a remote/running process across an operator's
cutover. A changed base requires a new review. This PR provides no hot reload,
production enrollment, new-card proof acquisition, file installation or scheduling.

### Explicit initial-seed region-list selection

For disagreements between authentic **initial regional** histories, operators may
add `keepRegionLists` to the manifest. Each entry selects the zero-based source
index whose complete list should be kept for one proven pilot, with a nonempty
review reason:

```json
{
  "version": 1,
  "sources": [
    { "friendsFile": "region-a-friends.json", "bindingsFile": "region-a-bindings.json" },
    { "friendsFile": "region-b-friends.json", "bindingsFile": "region-b-bindings.json" }
  ],
  "keepRegionLists": [
    { "pilotId": 1000001, "source": 0, "reason": "Operators reviewed ownership, consent and removals; keep region A." }
  ]
}
```

IDs in this example are synthetic. Selections must name a pilot proven in that
source; duplicates, invalid source indices and missing reasons are refused.
Every owner whose overlapping history disagrees needs an explicit selection. Where
both endpoint owners select histories, their choice for the pair must agree on
absence, friendship vs pending, and pending direction; disagreement remains a
conflict. A pending record is copied as pending and can never become mutual by
combining opposite requests. An accepted friendship must already exist in the
selected snapshot, not be synthesized.

The private report records `resolutions` (including reason/source/pilot) and
`reviewedConflicts` alongside all remaining blocking conflicts; the fingerprint
includes the selections and original input bytes. **Blocks from every source are
always retained**. A selection cannot drop a block, override a conflicting card
binding or create a selected link across a block. Choose a history without that link
to retain the block, or resolve it through a separately evidenced offline process.
There is no implicit unblock, identity override, canonicalization or reciprocal-consent
shortcut, and no region-list selection is accepted during incremental enrollment.

## Optional outage-only read snapshots

With `ReadCacheSeconds > 0`, a gateway can retain successful list pages privately in
bounded memory. Only list `GET /tag/friends/{pilot}` pages qualify; blocked-ID
`/{pilot}/blocked` replies, mutations, capabilities, auth/conflict/rate-limit failures,
TLS refusal, malformed/oversized responses and all other APIs never fall back.
Normal successful replies are unchanged.

A genuine transport outage or timeout retains HTTP 502/504 and the original
`ok:false`, `error`, `message` and may add:

```text
stale: true
readOnly: true
cachedAtUtc: UTC ISO timestamp
cacheAgeSeconds: integer >= 0
cacheMaxAgeSeconds: integer 1..300
cachedFor: { pilotId, tab, page, pageSize, q, sort, dir }
cachedPage: original successful FriendPage
```

`cachedFor` describes requested MVC arguments, not the clamped/result page.
Missing query defaults are tab `"friends"`, page 1, pageSize 25, other strings `""`.
The cache key includes verified card identity, pilot/path/all query arguments,
local caller-key ID and authority/config/credential generation. No card key or
binding digest is exposed in the response. HTTP responses use `no-store`/`no-cache`.
Cache age is measured with a monotonic clock and memory does not survive restart.

Every local mutation attempt invalidates all gateway snapshots. A generation
barrier prevents an older in-flight read from repopulating them after that attempt.
Security/conflict/rate failures also invalidate snapshots. A companion Client must
validate the complete error envelope and current card/registry/request context,
show outage and as-of information, disable every mutation control and skip NG,
profile and enrichment writes. Old Clients safely remain in the explicit error
path rather than treating stale content as authoritative or a successful empty list.

**No cross-gateway invalidation guarantee during an outage:** another gateway may
have removed or blocked a contact after this snapshot. The warning/read-only state
and short TTL are intentional; cached contacts never authorize a write, matching
decision, block enforcement or ownership claim. Refresh successfully before acting.

## Rollout boundary

Before any activation: review authority ownership, explicit six-region participation
and key permissions, reconcile authenticated pilot identity collisions, preserve and
review all existing histories (especially pending consent, removals and blocks),
prepare an audited migration/backup and restore plan, and update Client error/copy
handling. Only explicit offline reviewed seeding is provided: naively unioning pending requests can
fabricate mutual consent and unioning old state can resurrect removed relationships.
Do not enable a new empty authority and call it preservation of existing lists.

Synthetic tests exercise six loopback gateways, card proof/ownership isolation,
request/accept/list, remove/block/unblock, replay after restart, failed commit,
gateway outage/timeout/oversized response, and unchanged shared-off behavior.
Follow-up cases cover seed conflicts/input-change refusal, no-overwrite publication,
ownership before first claim, no authority snapshot writes on repeated reads,
cache principal/query/config partitioning, expiry/bounds, failed mutation invalidation,
late-response generation barriers, and exclusions for TLS/auth/block-ID replies.
Newest review cases also cover incremental identity-only enrollment with unchanged
friends/replay state across restart, changed-base/rebinding/graph-update refusal,
audited region selection and conflicting endpoint choices, block retention, per-card
and global replay boundaries, no live-barrier eviction, and expiry releasing quota.
Live cards, contacts, operator credentials, deployment and real matching are not
part of this change's validation.

A separately hosted service on a mutually trusted host and nightly backups are
reasonable operator proposals, not infrastructure provisioned or scheduled by this
change. Choose the owner/host, protected backups/restore verification and a six-region
maintenance day together; no date, paid hosting or production action is implied.
