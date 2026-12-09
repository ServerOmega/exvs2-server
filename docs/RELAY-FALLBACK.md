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
| `PacketsPerSecondPerLeg` / `BytesPerSecondPerLeg` | `250` / `49152` | Per seat forwarding limits. |
| `LogSessions` | `true` | One line per session start and end (room id, seat counts; no addresses). |

## Repeat-failure bench

A short room whose cab's traffic went through the relay says nothing about that cab's own connection, so the bench
does not count it (`Matchmaker.RelayedInRoom`, defaulting to the relay's own record).
