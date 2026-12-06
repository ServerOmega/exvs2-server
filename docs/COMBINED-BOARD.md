# Combined community board (design and first pieces)

One board for every server on a master list, one row per player. Status: **design, with the merge rule and the matchmaker
feed rows built and tested; the signed feed endpoint, the master's pull loop and the public master endpoint are not wired yet.**

## What players see

The Client's Leaderboards page opens on **Community**. A **Server** picker offers **All servers** and the server the Client is
set to. "All servers" is the merged board. A player who played on several servers shows once. If some servers didn't answer the
master, a small note says so ("2 of 3 servers answered. Skipped: Paris."). No address is ever shown.

## Identity: one player, one id, no secrets

Every card already has an opaque **board key**: the first 16 bytes of HMAC(card secret, "exvs2-leaderboard-v1"). It is derived
from the card itself, so it is the same on every server and survives a Client move, and cards imported from an old card server
keep the key that server gave them (`CardStore.BoardKeys`). It is not a card id, pilot id or access code.

The key is never published. A matchmaker turns it into a **player id** for the master: `p1-` + 24 hex digits of
SHA-256("exvs2-combined-v1:" + key) (`BoardPid.Of`). It can't be turned back into the key, the card id, the pilot id or the
access code. The id only travels on the signed feed from a matchmaker to a master and is dropped when the master merges, so
**the public combined board has no id of any kind**, and neither does the page the Client shows.

Why not publish the id on each matchmaker's public board and let every Client merge? A server that wants to cheat could then
copy a victim's id from any public board and push inflated numbers under it. With the id only on the signed feed, a server can
only misreport players who actually connected to it.

Names are never used to match players: two players called Amuro stay two rows.

## Merge rules (per player and board)

Each server sends, per player: the numbers its own board shows (**confirmed**, after the confirmed-match gate), and the card's
own lifetime total from its snapshot (**reported**).

| Value | Rule |
|---|---|
| Wins, losses | Sum of confirmed over the servers, **never more than the largest reported total** for that card |
| Class, grade, rate | One row's values: the highest class, then rate; ties go to the row with more matches |
| Favorite suit | From the row with the most matches that names a suit |
| Name | Hidden if any server says hidden; otherwise the row with the most matches |
| Minimum matches | The master's own minimum applies to the merged total |
| Ranking | Same as a single board: class, rate, Wilson score, matches (Mix: Wilson, wins, matches) |

Options that were weighed:

1. **Sum** the servers. Right when each server counted different matches, but counts a card twice when two servers share a
   baseline or show the raw snapshot.
2. **Best single row** (most matches). Never double counts, but a player with 30 matches on one server and 20 on another shows 30.
3. **Sum, capped by the card's reported total** (chosen). Equals the true total when the servers counted different matches and
   falls back to the card's own total when they overlap. A feed without `reported` (an older matchmaker) counts as
   reported = confirmed, which makes it option 2 for that player.

Rate can't be added: a class rate is one number per card. Taking the highest is safe because a server only lets a rank climb by a
limited step per confirmed match (`RankFromConfirmed`).

Switching or moving servers never changes a total and never makes a second row: the new server's row starts at zero and the
reported total keeps the cap. `CombinedBoardTests.Switching_servers_never_changes_a_total_or_makes_a_second_row` covers it.

## Where the merge runs: the master

| | Master merges (chosen) | Each Client asks every server |
|---|---|---|
| Identity | Id stays on the signed feed | Id would have to be public (see above) |
| Servers that don't know the player | Not involved | Client needs every server's public board on and reachable |
| Load | One pull per server per minute, one cached reply for all Clients | Every Client x every server x 3 boards on each page view |
| Offline servers | Master keeps the last good feed (shown as skipped when stale) | Each Client waits for its own timeouts |
| Trust | One place to block a server, drop unverified servers, clamp numbers | Every Client trusts every server alone |
| Needs | Master update, matchmaker feed | Matchmaker update only |

A Client that finds the master has no combined board yet falls back to asking the servers' public boards, one row per server a
pilot played on (no merging possible without ids).

Servers can still lie about their own players. Limits: rows per server are capped (`MaxRowsPerServer`), numbers are clamped, only
servers the master marks `verified` count by default, and the operator blocklist drops a server from the merge. A lie can never
reach players who never connected to that server.

## Pieces

Built here:

- `Server-Infinite/Matchmaking/BoardPid.cs`: the player id.
- `LeaderboardStore.AggregatorRows(board)`: every card with a confirmed match (below the public minimum too), with `Confirmed`
  and `Reported`, hidden players with no name, never the key. Tests: `CombinedBoardFeedTests`.
- `MasterServer/Boards/CombinedBoard.cs`: the merge, pure and tested (`CombinedBoardTests`).

To wire (not done):

- Matchmaker `GET /fed/v1/board?board=` answering a request signed by a master it trusts (`FedSigning`, audience = the matchmaker's
  server id), body `{ "board": "...", "rows": [ { "pid", "name", "hidden", "confirmed": {...}, "reported": {...} } ] }`, only when
  `Leaderboard.Enabled` and a new `Leaderboard.ShareWithMasters` (default on) are set.
- Master: pull every verified server's feed each 60 s (stagger, 3 s timeout, keep the last good feed up to 15 min), merge, cache.
- Master `GET /api/v1/leaderboard/{board}?limit=` (public, rate limited like `/api/v1/servers`): the merged page
  (`CombinedBoard.Page`) plus `servers: { listed, answered, skipped: [names] }` and `service: "exvs2-master"`.
- Client: ask the master's endpoint first for the All servers board, fall back to the per-server public boards.
