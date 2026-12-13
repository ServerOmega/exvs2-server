# Room IPv6 flag

Current room can tag a player who had trouble connecting and whose PC has no usable IPv6. Each player's own Client says whether its PC
has IPv6, and the matchmaker adds that one yes / no to the player's seat in the room view, so every Client of the room sees it.

## Wire

- **Client to matchmaker:** a row in the `self` list of `POST /tag/room/ping` (the same list that carries a cab's live numbers and relay
  reports): `{ "sk": <the cab's seat key>, "kind": "v6", "ipv6": true | false }`. Only a boolean; "unknown" is never sent, and there is no
  address. The Client takes the hook's own word first (its "Ipv6Direct" log line), then this PC's network adapters, and repeats the row
  about every 20 seconds and when the answer changes.
- **Matchmaker to Clients:** the seat in `GET /tag/room/{pilotId}` (and the partner room view) carries `"ipv6": true | false`. The field is left
  out when nobody reported for that seat.

## Rules

- Only seats homed on the receiving server are accepted from its own Clients. A claim about another server's seat, or about a key that is
  not a seat of the room, is ignored (same rule as the relay reports).
- Other servers of the room get the rows with the rest of the room's live data; a peer may speak for its own seats only (or any seat when it
  is the room's host, which passes on the other homes' rows).
- The flag is a fact about the PC, not a live number, so it is kept for `Ipv6ReportTtl` (30 minutes, the life of the room's shared data)
  instead of the few seconds live numbers last.
- Compatibility is additive. An older matchmaker drops the unknown `kind`; an older Client never sends it; an older Client ignores the
  seat's `ipv6` field. Not reported means unknown, and the Client shows no tag.
