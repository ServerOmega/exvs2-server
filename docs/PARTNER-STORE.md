# Partner stores (Route Battle across homes)

Added 2026-12-16. Off by default (`PartnerStore.Enabled`).

Route Battle picks its partner in the store (the LM) and never searches the online matchmaker, so until now two
players could team up only when both cabs were on the same LM. With partner stores the two players get a store of
their own on the LM hub, wherever they live.

## Flow

1. Each player's Client asks: `POST /tag/partner-store/{pilotId}` with
   `{ "partner": <pilot id, or 0 for Find a Partner>, "cabId": <the cab's terminal id>, "seat": <1-4>, "card": <signed hub pass request> }`.
   Same /tag secret and card proof rules as `/tag/room`. The card request is checked like `POST /hub/pass` (signature,
   clock, used once).
2. Until the other player has asked too: `{ ok, state: "waiting", retryMs }`; the Client asks again. An ask waits
   `AskSeconds` (default 30).
3. When both have asked (for each other, or both Find a Partner, first come first served):
   `{ ok, state: "paired", store, roomId, lm: "pair-<store>", seat, cabId, partner: { pilotId, seat, cabId }, hub: { host, port, keyPin }, grant, expires }`.
   The first to ask keeps their seat; the other moves to another seat if both use the same one (`seat`/`cabId` say
   which). `hub` fields are empty when `PartnerStore.HubHost` is not set (the Client uses its own hub setting).
4. While paired (`PairMinutes`, default 120), every hub pass this server signs for either card carries
   `"store": "<store>"`; the hub lets only those cards into LM `pair-<store>` (exvs2-lm-standin docs/PARTNER-STORE.md).
5. `DELETE /tag/partner-store/{pilotId}` stops asking or ends the pair.

## The hook grant

`grant` is a normal relay grant for a two-seat session on this server's relay that is **signaling only**: hole punch,
port probe and IPv6 candidates. Game data sent to it is dropped even when `Relay.ForwardData` is on; there is no
relayed play for partner stores. The other seat is listed at the stand-in address its cab is shown in the store,
`198.18.<seat>.<last byte of its LAN address>:48000+seat`, and `first=` tells the hook to punch at once (the stand-in
address only names the peer; it is never a real host). When the direct path can't be made, the fix is the player's
connection (router, VPN, CGNAT), as for online play.

## Config

```json
"PartnerStore": { "Enabled": true, "HubHost": "", "HubPort": 0, "HubKeyPin": "", "AskSeconds": 30, "PairMinutes": 120, "FindMatchesInvites": false }
```

Needs `HubPass.Enabled` and `Relay.Enabled` on this server, and `"pairStores": { "enabled": true }` in the hub's lms.json.
v1 limit: both players on this matchmaker.
