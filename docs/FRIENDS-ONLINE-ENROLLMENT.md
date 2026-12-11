# Online authority enrollment for approved card bindings

This opt-in extension follows [shared friends](SHARED-FRIENDS.md). It allows the
authority to enroll a **previously operator-approved** Friend ID/card binding on
the next authenticated gateway request, without stopping the authority or writing
another authority seed for every new player. It does not automatically approve an
arbitrary new card, change a Friend ID, or provision/deploy a service.

## Why an approval ledger is necessary

`X-Pilot-Proof` proves possession of a card signing key. It signs an asserted numeric
Friend ID; it does not contain an independently issued certificate proving that
the ID belongs to that card. Existing regional `TagKeyStore.Bind` is first-proof-wins
for an unknown ID. A gateway signing that first-use record alone would allow an
attacker to claim another region's unimported ID with a new self-generated key.

Therefore enrollment requires **all** of:

1. A separate local operator approval of the exact Friend ID/card-pass binding,
   based on independently reviewed ownership/allocation evidence, not merely that
   an untrusted Client's first signature verified.
2. The same binding already present in the gateway's accepted regional proof-binding
   registry **before this request's first proof is processed**.
3. A valid original end-to-end card proof plus a fresh, audience- and request-bound
   attestation from an explicitly authorized enrollment gateway.

The approval ledger is the ownership trust source; the card proof demonstrates
current possession. The authority explicitly delegates this narrow assertion to
listed gateways and their operators. A compromised/misconfigured enrollment gateway
or an incorrect operator approval can falsely enroll an unknown ID; HMAC signatures
do not independently prove a false approval true. Complete the initial reviewed
identity migration and resolve regional collisions before enabling this option.
Known authority ownership always wins and cannot be overwritten by an attestation.

If zero operator approval for previously unknown cards is required, a future
issuer-backed, collision-safe identity/allocation contract is needed. This change
does not claim that existing self-signatures supply that missing ownership proof.

## Explicit configuration

`CardServerConfig.Friends.Shared.Enrollment.Enabled` defaults to **false**.
The existing offline seed/import and incremental enrollment workflows remain
available. Online enrollment requires `RequireSeededIdentities=true`, preserving
fail-closed behavior for every unknown identity without an approved attestation.
Ordinary friends API authorization and restricted key checks remain in force.

| Field under `Friends.Shared.Enrollment` | Scope and meaning |
|---|---|
| `Enabled` | Gateway/authority: opt-in, false by default |
| `Audience` | Both: same operator-selected authority identifier, 1..128 ASCII letters/digits/`-_.`; not chosen from an inbound header |
| `MaxAgeSeconds` | Authority: attestation lifetime, 5..120 seconds, default 30; future tolerance is only 5 seconds |
| `EligibilityFile` | Gateway: protected local operator ledger, never a user-uploaded file |
| `AutoApproveIssuedIdentities` | Gateway: opt-in, false by default; also counts a binding as approved when this gateway's own card database issued that Friend ID (see [Optional approval for identities this gateway issued](#optional-approval-for-identities-this-gateway-issued)) |
| `GatewayKeyId` | Gateway: ID of its existing restricted server-id-0 authority key; must match `AuthorityKey` |
| `GatewaySecret` | Gateway: separate random 32-byte enrollment HMAC key, base64/base64url encoded; excluded from config dumps |
| `Gateways` | Authority: explicitly permitted enrollment gateways; no automatic registration/enrollment trust |
| `Gateways[].KeyId` | Must also occur in ordinary `Friends.Shared.GatewayKeyIds` |
| `Gateways[].Secret` | That gateway's dedicated enrollment secret; different per gateway and not the shared tag secret; excluded from dumps |
| `Gateways[].MaxIdentities` | Durable lifetime enrollment allocation for that gateway, 1..200000, default 500; global `MaxIdentities` still applies |

Use separate random secrets, not regional Client keys, `OnlineTag.TagSecret`, or
the ordinary `AuthorityKey`. Store them in protected local configuration or the
matching environment settings, not git, logs or chat. Secure the gateway's approval
ledger with operator-only write permission; exposing it to Client processes turns
local write access into authority enrollment permission. Keep gateway/authority
clocks synchronized. Enable only the participating gateways explicitly.

Removing a gateway from the authority's enrollment list or disabling enrollment
stops its future enrollments. Revoking its ordinary tag key also prevents requests.
No new key issuance, registration, trust grant, role assignment or secret generation
is performed by this change.

## Approving a binding on a gateway

An operator obtains the card-pass public identifier from a trusted private source,
independently reviews the Friend ID/card ownership, and records the reason locally:

```text
Server-Infinite friends-eligibility approve FILE PILOT_ID CARD_PASS_ID REVIEW_REASON
Server-Infinite friends-eligibility revoke FILE PILOT_ID [CARD_PASS_ID]
```

`CARD_PASS_ID` is the existing 22-character public-key fingerprint used by accepted
pilot bindings, **not** an access code, private key, chip identifier or tag secret.
Use private identifiers only on the protected administration host. A valid signature
or first-use registry entry alone is not the independent review.

The CLI updates only that local ledger, serializes administrator changes under a
local lock, flushes an atomic replacement, and prints no card/ID values. It cannot
rebind an existing ID to another card or alias one card to another ID. A revoked
entry continues reserving that ownership; reapproval requires the same binding.
There is no user-facing approval API, and a regional binding alone never approves
anything. The only automatic path is the opt-in one below, which depends on what this
gateway's own card database recorded when it created the Friend ID.

`revoke` without a card name needs an existing entry. To block a Friend ID that was never
approved by hand (for example one the gateway would otherwise auto-approve), name the card:
`revoke FILE PILOT_ID CARD_PASS_ID` adds a revoked entry with that binding. A revoked entry
for a Friend ID or card always wins over automatic approval.

The ledger is version 1 with `entries` containing `pilotId`, `card`, `approvedUtc`,
`reason`, and `revoked`. It is limited to 20000 records / 8 MiB. Gateways read a
bounded complete snapshot before validating the request. Missing ledger/entry means
no approval; malformed/unreadable ledgers return an explicit operator error, not
automatic enrollment or successful empty lists.

If the regional binding did not preexist the current request, that request cannot
produce an attestation even if an operator ledger entry exists. Normal regional
proof handling may establish the local binding, but approval stays separate. A
later user refresh can then proceed after both prerequisites exist; no automatic
friend mutation retry is introduced.

Revoking ledger eligibility prevents **future** attestations. It does not delete
already-enrolled identities, revoke a card's existing authority permissions, unblock
players, remove friendships, or rewrite audit/history data. Use a separately reviewed
operator process for an ownership incident, preserving collisions and historical data.

## Optional approval for identities this gateway issued

`Friends.Shared.Enrollment.AutoApproveIssuedIdentities` (gateway only, default **false**)
lets a gateway count a binding as approved without a manual ledger entry when its own
card database issued that Friend ID. It exists so an operator does not have to approve
every new player by hand on the server that created the player's card.

What the gateway records: when the new-card path creates a card row, and only then, it
stores the card server ID in force and the UTC time on that row
(`FriendIdIssuedServerId`, `FriendIdIssuedUtc`), and only when the server has a card
server ID, since an unprefixed ID cannot be told apart from another server's. No other
code path sets these values, and a client request cannot supply them.

A request is auto-approved only when **all** of these hold:

1. The setting is on, enrollment is enabled, and the gateway has a card server ID.
2. The Friend ID carries this gateway's card server ID and names a local card row.
3. That row has the recorded provenance with the same card server ID, and the card has
   finished registration (a card that is still pending has not been issued its ID).
4. The Friend ID was already bound to the proving card in the accepted regional binding
   registry before this request, and that binding was made at or after the time the ID
   was issued.
5. The operator ledger has **no** entry for that Friend ID or that card. Any entry, revoked
   or conflicting, wins: a revoked entry blocks auto-approval, and a manual approval is
   used as written.

The attestation is built the same way as a manual one. The approval hash covers the Friend
ID, card, the binding time and the reason `auto: gateway-issued`, so the authority's private
audit can tell the two kinds of approval apart by hash, and the authority needs no change.
Nothing is written to the ledger; revoke or approve it explicitly to override.

Limits to understand before turning it on:

- **Older rows are never auto-eligible.** Rows created before this provenance existed, rows
  copied in from another database, and rows with a different recorded card server ID have
  no provenance. The card database cannot reliably tell those apart from locally issued
  ones, so they keep needing a manual approval.
- **The link to the card is the regional binding.** The card database holds the card's access
  code and chip ID, never its signing key, which only the Client can derive. So the gateway
  can prove it issued the Friend ID, but the match between that ID and a card key is still
  the first accepted proof, as for every regional binding. Auto-approval narrows who can be
  approved to IDs the gateway issued, whose first proof arrived after the ID was issued and
  went through the ordinary key and ownership checks. It does not turn a first-use binding
  into an ownership proof: someone who knows an issued ID and can act for it on the gateway
  could bind their own key before the owner's first request. Keep the setting off where that
  matters, and use a manual approval for those cases.
- Operators who want to stop an auto-approved player later use `revoke`, which only blocks
  future attestations (see above).

## Authority verification and commit

Gateways never forward a Client-supplied enrollment header. They issue their own
`X-Friends-Enrollment` only after successful local card proof/ownership checks and
matching both a preexisting binding and the request-start approval snapshot.
The dedicated HMAC-SHA256 transcript includes a versioned scheme, authority audience,
gateway key ID, acting pilot/card identity, HTTP method, exact path/query, body hash,
original proof hash, approval-record hash/time, issuance time and random nonce.
The reason remains private on the gateway; only its approval hash/time is attested.

The authority checks the original card proof independently, its ordinary live
restricted gateway key and both explicit allowlists, the dedicated enrollment
signature, audience, freshness and exact request/proof binding. Invalid, stale,
wrong-audience/gateway, unsigned, revoked or unapproved requests fail closed.
Existing identity conflicts/divergent IDs are never autoaliased or overwritten.
Only the **acting** approved identity may enroll. Targets must already be enrolled;
a friend request to an unknown target does not create that target or partially
enroll its sender. A newly approved player can first open their own friends list.

First enrollment, its private audit record, the original proof replay barrier and
any original friend operation commit in the same flushed atomic authority snapshot.
On storage failure no candidate identity/relationship/audit is published. Concurrent
same-card/same-ID enrollments converge to one identity/audit without consuming more
enrollment quota; conflicting ownership loses explicitly. Reads after enrollment
remain memory-backed. An original mutation proof cannot be reapplied after remove,
block or restart. A newly signed refresh is allowed and does not reenroll the card;
there is no automatic replay of a failed or uncertain mutation.

Existing global/per-card replay and identity caps remain effective; gateway lifetime
enrollment allocations are counted from durable audit state and survive restart.
Ordinary source/rate limits still apply. The private audit retains gateway, approved
pilot/card, approval hash/time and attestation nonce/time; do not export it publicly.
Back up this snapshot with the existing authority and tag-key state as before.
The first online enrollment upgrades the outer authority snapshot to version 2,
so older binaries refuse to open it rather than silently dropping the enrollment
audit/quotas on their next write. The inner friends graph remains version 1.
Unchanged seeded-only authorities keep version 1. Updated offline incremental
imports preserve version-2 audit and replay data. Do not edit the version back or
strip audit fields to downgrade; restore a reviewed consistent backup using an
operator-approved restore procedure.

API shapes/capabilities are unchanged. Existing typed errors describe unapproved
identities (`friends-identity-unseeded`), conflicting ownership/divergent IDs, identity
quota (`friends-identity-limit`), proof rejection and storage failures. Eligibility
ledger failures use `friends-authority-auth`. No Client signing/auth change is needed,
and stale read snapshots are never evidence for enrollment or permission to mutate.

## Rollout boundary

The operator's deployment, their service ownership, backup
administrator/read-access arrangements and initial pilot
are deployment context only. This PR creates none of those resources or permissions
and does not deploy or enroll live users. Participation remains configurable:
an initial pilot can precede the eventual wider rollout without
hardcoded hosts, credentials or automatic trust.

Remaining operator work: choose the service/audience and explicit enrollment gateways,
review initial data/identity migration, configure dedicated keys and quotas, protect
the ledgers, approve each new eligible binding on its gateway (or opt in to automatic approval of identities that gateway issued, with its limits above), and agree hosting,
backup access, restore checks and rollout timing. The next valid request for an
already-approved binding then enrolls it online at the authority; no per-player
authority offline seed update is required.
