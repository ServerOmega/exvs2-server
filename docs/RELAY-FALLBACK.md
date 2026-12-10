# Relay fallback

Some cabs can't reach each other directly: a player behind carrier-grade NAT (many mobile and some fiber ISPs), or
two players both behind NATs that change ports. Those rooms used to end before the match loaded. With the relay
fallback, the matchmaker runs a small UDP relay and only the pairs that can't connect directly send their game
traffic through it. Everyone else stays direct, so ping is unchanged for them.

## How it works

1. A room forms. The server hosting the room creates a relay session for it with a random session id and one key per
   seat (derived from `relay-secret.bin`).
2. Each card's Client gets its seat's grant with the room view it already polls (`GET /tag/room/{pilotId}`, field
   `relay`; also on its own at `GET /tag/relay/{pilotId}`, same `/tag` secret and card proof) and writes it into that
   cab's game folder (`xinput-hook-relay.txt`). It removes the file when the room is over.
3. The cab's hook registers with the relay from the game's own UDP socket and keeps every pair direct. A pair moves to
   the relay when its direct path fails, when the grant marks it "relay first" (predicted: CGNAT address, no public
   address, or both seats behind port-changing NATs), or when the other cab already relays to it. The relay must list
   the other cab as registered, so a cab with an older Client or hook is never switched.
4. The relay checks each datagram's MAC with the sender's key, re-signs it with the receiver's key and forwards it,
   only between seats of the same live session, within per-seat rate limits.

Cross-server rooms use the hosting server's relay, and only when every server in the room advertises `fed-relay-v1`;
the host sends each home its own seats' part with the commit. Otherwise the room plays direct, exactly as before.
Old servers (no `/tag/relay`), old Clients and old hooks all mean direct play.

## Config (`CardServerConfig.Relay`, on by default)

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Run the relay. |
| `Port` | `28093` | UDP port. Open it for UDP in the firewall; without it every pair plays direct. |
| `PublicIp` | `""` | Address cabs send relay traffic to. Empty = `OnlineMatching.StunHost` when it is an IPv4 address. |
| `BindIp` | `""` | Local bind address (empty = any). |
| `SecretFile` | `relay-secret.bin` | Created on first run. |
| `RelayFirstPrediction` | `true` | Start predicted pairs on the relay at once. |
| `SessionMaxSeconds` | `1800` | A session ends this long after its room formed. |
| `MaxSessions` | `1024` | Oldest sessions are dropped beyond this. |
| `PacketsPerSecondPerLeg` / `BytesPerSecondPerLeg` | `300` / `98304` | Forwarding limits per sending seat **and per peer it relays to** (a seat that relays to three peers has three budgets). HELLO, KEEPALIVE, punch requests and probes use a separate small control budget and never take game-data budget. Over-budget datagrams are counted; the log shows one `RELAY throttled room=… seat=…` warning per seat at most every 10 s, and the `RELAY end` line carries `dropped=` and `throttled=`. |
| `LogSessions` | `true` | One line per session start and end (room id, seat counts; no addresses). |
| `HolePunch` | `true` | Coordinate hole punches for cabs whose hook has `HolePunch=1` (others are not affected). |
| `ProbePort` | `28094` | Second UDP port (never answers) where cabs send one probe so the relay sees whether their router changes ports. Open it for UDP too. 0 = none (punches without port guessing). |
| `PunchSprayPorts` | `16` | Predicted ports a cab tries for a peer whose router changes ports (0-32). |
| `PunchDelayMs` | `150` | Both cabs punch this long after the relay's go. |
| `Ipv6Signal` | `true` | Pass IPv6 candidates between the cabs of a room whose hooks have `Ipv6Direct=1` (others are not affected). The server needs no IPv6 address. |

## IPv6 direct (hook `Ipv6Direct=1`)

A cab with a usable global IPv6 address (not Teredo or 6to4) opens a second, IPv6 socket in the game process on the
same port number and adds that address to its HELLO / KEEPALIVE (flags bit 1, 16-byte address, port, and a mask of
the V6_GO messages it already holds). When two cabs of a room both have one, the relay sends each a V6_GO (type 13)
with the other's IPv6 address, a shared start and a pair key (hidden the same way as in PUNCH_GO). Both cabs then
send signed checks to each other over IPv6; once a check is answered, the game's datagrams for that player go over
IPv6, still shown to the game as coming from the IPv4 address it dials. If IPv6 goes quiet, the pair falls back to
IPv4 direct, hole punch or relay exactly as before. No ports need opening (both sides send first, which opens home
firewalls), and the game itself keeps using IPv4. The relay never logs addresses; the session end line counts
`v6seats` and `v6pairs`.

## Hole punch (hook `HolePunch=1`)

Per pair the order is direct, then a coordinated hole punch (at most about 1 s), then the relay. When a pair would go
to the relay and both cabs said they can punch, the cab sends `PUNCH_REQ`; the relay sends `PUNCH_GO` to both cabs (at
most 2 per pair per room, 3 s apart) with a shared start, the other cab's outside address as the relay sees it, its
port step (from the probe port) and a per-pair key hidden with a pad from each cab's own key. Both cabs then send small
signed punch datagrams to each other from the game socket at the same moment, plus up to `PunchSprayPorts` predicted
ports for a router that changes ports. The punch datagrams never reach the game. No answer: the relay, as before.

It helps a port-changing router paired with an ordinary home router, and carrier-grade NAT that keeps one outside port
for every destination. It rarely helps two port-changing routers, and it doesn't help carrier-grade NAT or routers that
pick random ports when the other side also filters by port; those pairs stay on the relay.

## Showing who is on the relay

A seat counts as "on the relay" while game data to or from it went through the relay within the last 10 seconds, so the
mark clears by itself once the pair goes direct or the match is over. Only the server that carries the room's relay can
see this; for a room whose relay is hosted by another server, nothing is sent (absent means direct or unknown, never "no").

- `GET /tag/room/{pilotId}`: each human seat may carry `relayed: true` and `relaySlot` (0-based slot in the room's relay
  session; the hook's relay state names seats `slot + 1`). `relaySlot` is also sent for a room whose relay another server
  hosts, so a Client can match its own cab's relay state to seats.
- `GET /players`: a row may carry `relayed: true` while that player's seat in the current match uses the relay.

Both fields are left out when not true, so older Clients and peers ignore them. They are flags only: no addresses, keys or ids.

### Cabs' own relay reports (works across servers)

A server can only see the relay traffic it carries itself. So each Client also reports what its cabs' hooks say, in the
`self` list of `POST /tag/room/ping`: `{ "sk": <the cab's seat key>, "kind": "relay", "slots": [<relay slots of the peers it
reaches through the relay>] }`. An empty list clears the report at once; otherwise it counts for 10 seconds
(`RelayReportTtl`), so a Client sends it about once a second. The reporting cab and the peers named by `slots` show as
`relayed`, in the room view and on `/players`, on every server of the room.

- Only seats homed on the receiving server are accepted from its own Clients. A claim about another server's seat, or about a
  key that isn't a seat of the room, is ignored.
- Other servers of the room get the reports with the rest of the room's live data. A peer may speak for its own seats (or any
  seat when it is the room's host, which passes on the other homes' reports), never for a seat homed on the receiving
  server.
- The wire stays additive: an older server drops the unknown kind, an older Client never sends it, and nothing is sent when no
  cab has a relay grant.

## Repeat-failure bench

A short room whose cab's traffic went through the relay says nothing about that cab's own connection, so the bench
does not count it (`Matchmaker.RelayedInRoom`, defaulting to the relay's own record).
