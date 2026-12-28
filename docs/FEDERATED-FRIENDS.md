# Federated friends (peer to peer)

Cross-server friends without a central friends server. On by default since 0.7.3 for federated servers.

## Short version

- Every eligible player has one **friends home**: a server their card picked. Their friends list lives there, in the normal friends store.
- When two players live on different homes, the two homes talk to each other directly over the signed federation channel (POST /fed/v1/friends/{op}).
- A cross-server friendship exists only after **both homes confirm** it. Until then the row shows as pending or confirming.
- Every cross-server change carries the player's own **card proof** (the X-Pilot-Proof the Client already sends), so a server can't invent consent for a player on another server.
- Online status (presence) is shared **only between mutual friends**.
- Delivery uses a durable outbox with retries. Servers that were apart compare their cross-server pairs when they meet again.

## Why the home is picked by the card, not by the id

Wire pilot ids are made by the Client (the block in front of the id is the block the Client was issued), so
the id says nothing about which server a player uses. The same id can be in use on several servers, always with the
same card. So the home can't come from the id: it comes from the player's card.

## Who takes part

A player takes part when:

- Friends.Federated.Enabled is on (it needs Federation.Enabled too),
- the request carries a verified card proof for that player (newer Clients), and
- the id is eligible: at least one block (1,000,000) and not in Friends.Federated.ExcludedBlocks (default 0, 3, 4, 884:
  legacy, test and cabinet-side ids).

Everyone else (older Clients without proofs, cabinet calls, excluded ids) keeps the single-server friends path, unchanged.

## Homes

- **Implicit home**: the first friends call a player's card signs, on a server where nobody else holds the player, makes
  that server the home. The server first asks its friends peers (locate) and only claims when nobody answers with a
  record. Other servers trust an implicit record only when it comes from that same server.
- **Explicit home**: POST /tag/friends/home {pilotId, serverId}, signed by the card. The record is self-certifying (the
  card signed the server id), so any server can pass it on. "Move my friends list to this server" in the Client sends
  this.
- **Ranking**: explicit beats implicit; a newer explicit record wins; for implicit records the earliest claim wins (ties go
  to the lower server id). When two servers both claimed a player while they couldn't reach each other, the loser
  hands its copy to the winner (merge) and steps aside.
- **Card check**: a record whose card doesn't match the card already known for that player is refused, so a different
  card can't take over a player's id.
- **Calls on another server**: when a player's Client talks to a server that isn't their home, that server forwards the
  call (proxy) with the proof. The home checks the proof again (5 minute window, one use) and that the forwarded call is
  exactly the one the card signed.

### Moving home

1. The player asks the new server to be their home (signed).
2. The new server finds the old home and asks it to hand over (handover).
3. The old home checks that the card matches and the record is newer, returns the accepted friendships and blocks, and
   keeps a pointer to the new home. Its own players who were friends with the mover now have a cross-server friend.
4. The new home merges the list. Others learn the new home the next time they look (locate, a "moved" answer, or
   presence).

If the old home does not answer, the signed move still succeeds. The new home keeps its own saved copy of that
player's list and merges accepted friendships and blocks from peers that do answer (the same older-list import).
Friends that lived only on the unreachable server come in when it returns: the new home retries handover, the newer
card-signed record wins, and the old home steps aside. A friend removed on the new home while the old one was away
stays removed. If the old home answers and refuses, the move is still refused.

### Older per-server lists

Before this, every server kept its own list. When a server becomes a player's home it asks its friends peers for what
they still hold for that player (legacy) and merges the **accepted** friendships and blocks. Pending requests aren't
merged.

## Friend operations

Kept at each home: one row per cross-server pair with a phase: sent, incoming, accepting, prepared, friends, failed.

- **Request**: the sender's home keeps an outgoing pending row and sends request (with the sender's proof). The other
  home adds an incoming row. A request to a player who blocked the sender is dropped quietly; the sender sees a normal
  outgoing request.
- **Accept** (three steps):
  1. The accepting home marks the pair accepting (it doesn't become friends yet) and sends accept with the player's proof.
  2. The requester's home checks its player really asked, marks prepared, and answers Prepared.
  3. The accepting home becomes friends and sends confirm; the requester's home becomes friends.
  If both players ask each other at the same time, the second request works as the accept.
- **Remove, decline, block**: applied at once at the player's own home, then remove is sent to the other home.
- **Unblock**: local only.

## Delivery, outages and sync

- Outbox: durable (Friends.Federated.StateFile), retries after 15 s, 1 min, 5 min, 30 min, 2 h, then every 6 h.
- Undelivered requests are dropped after RequestExpiryDays (7); other operations after OpExpiryDays (30).
- A card proof forwarded for one operation can't be reused for another.
- Sync: once a day, and as soon as a peer that failed comes back, the two homes compare their cross-server pairs.
  Removal wins: a pair one side no longer has is removed on the other. A pair stuck halfway (accepting / prepared) is
  finished.

## Presence

- Only for mutual friends, and only when the asking server is the asking player's home.
- Online = the card is in a cabinet on the home, or the player was seen on any server in the last 90 s (other servers
  tell the home in batches).
- The Friends list shows presence: online, offline or unknown (cached for PresenceTtlSeconds).

## Limits

| Setting | Default | What it limits |
|---|---|---|
| MaxNewRequestsPerSenderPerHour | 10 | new cross-server requests one player sends (checked at both homes) |
| MaxNewRequestsPerPeerPerHour | 60 | new requests one peer's players deliver here |
| MaxIncomingPerPeer | 2000 | pending incoming requests from one peer |
| MaxLocatesPerPeerPerMinute | 120 | home lookups from one peer |
| PresenceMinIntervalSeconds | 5 | presence questions from one peer |
| MutedPeers | empty | peers whose friend operations are refused (matchmaking is untouched) |
| AcceptRemoteRequests | true | false = this server's players don't receive cross-server requests |

Over the sender limit, the home answers RefusedLimit at once. Over a receiving server's limits, the request waits in the
sender's outbox and is delivered later.

## Configuration

    "Friends": {
      "Federated": {
        "Enabled": true,
        "StateFile": "friends_federated.json",
        "Presence": true,
        "ExcludedBlocks": [0, 3, 4, 884]
      }
    }

Peers taking part: configured Federation.Peers, and master-list peers when MasterListPeers.ShareFriends is on. Each
must advertise fed-friends-v1 in its descriptor (servers with Friends.Federated.Enabled do).

Friends.Federated.Enabled is on by default since 0.7.3. It only takes effect with Federation.Enabled, so a server that
isn't federated is unchanged. Set it to false to turn peer-to-peer friends off.

**Friends.Federated and Friends.Shared can't both be on.** If Friends.Shared.Mode isn't "off", shared mode wins: the
server logs a warning and peer-to-peer friends stay off. The shared-friends code stays in place and off by default.

## Client

The Client needs no change to work (its proofs already cover every /tag/friends call). Newer Clients also show:

- the home server of a friend on another server (home),
- online status for mutual friends (presence),
- cross-server progress (delivery: queued, sent, confirming, failed),
- "Move my friends list to this server" (POST /tag/friends/home).

GET /tag/friends/capabilities adds crossServer, presence, serverId and serverName when federated friends are on.

## Known limits

- Friend calls that arrive without a card proof (older Clients, cabinet-side calls) stay on the server they were made
  on, as before.
- Sync sends one peer's cross-server pairs in a single call (fine for thousands of pairs; very large servers would need paging).
- Online tag teams aren't made for cross-server friendships.
