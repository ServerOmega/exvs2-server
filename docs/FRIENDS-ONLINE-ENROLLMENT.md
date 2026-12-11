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
Server-Infinite friends-eligibility revoke FILE PILOT_ID
```

`CARD_PASS_ID` is the existing 22-character public-key fingerprint used by accepted
pilot bindings, **not** an access code, private key, chip identifier or tag secret.
Use private identifiers only on the protected administration host. A valid signature
or first-use registry entry alone is not the independent review.

The CLI updates only that local ledger, serializes administrator changes under a
local lock, flushes an atomic replacement, and prints no card/ID values. It cannot
rebind an existing ID to another card or alias one card to another ID. A revoked
entry continues reserving that ownership; reapproval requires the same binding.
There is no autoapprove-from-registry or user-facing approval API.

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
operator-approved migration/rollback procedure.

API shapes/capabilities are unchanged. Existing typed errors describe unapproved
identities (`friends-identity-unseeded`), conflicting ownership/divergent IDs, identity
quota (`friends-identity-limit`), proof rejection and storage failures. Eligibility
ledger failures use `friends-authority-auth`. No Client signing/auth change is needed,
and stale read snapshots are never evidence for enrollment or permission to mutate.

## Rollout boundary

The operator's proposed second service on Taipei, their service ownership, backup
administrator/read-access arrangements and initial **three external-server pilot**
are deployment context only. This PR creates none of those resources or permissions
and does not deploy or enroll live users. Participation remains configurable:
an initial three-server pilot can precede the eventual six-server rollout without
hardcoded hosts, credentials or automatic trust.

Remaining operator work: choose the service/audience and explicit enrollment gateways,
review initial data/identity migration, configure dedicated keys and quotas, protect
the ledgers, approve each new eligible binding on its gateway, and agree hosting,
backup access, restore checks and rollout timing. The next valid request for an
already-approved binding then enrolls it online at the authority; no per-player
authority offline seed update is required.
