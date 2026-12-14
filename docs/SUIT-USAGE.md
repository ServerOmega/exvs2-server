# Suit and burst usage

A matchmaker can show which suits and burst types its players use, summed over every card that shared its numbers.

- **Source.** A Client's leaderboard snapshot (`POST /tag/leaderboard/submit`) may carry `usage` on a card entry:
  `{ "suits": [[suitId, battles, wins], ...], "bursts": [[burstType, battles, wins], ...] }`. Burst types: 0 Extend, 1 Fighting, 2 Shooting.
  Counts only. Older Clients send none and are simply not counted. Rows are whitelisted (ids in range, counts bounded, wins never above
  battles, one row per id, at most 400 suits and 8 burst types per card).
- **Public answer.** `GET /leaderboard/usage` (same switches as `/leaderboard/data`: `Leaderboard.Enabled` and `Leaderboard.PublicPage`) returns
  `{ available, reason, minCards, cards, battles, updatedUtc, suits: [{ id, battles, wins, winRate }], bursts: [...] }`.
  No names, keys, pilot ids or addresses. A matchmaker without this endpoint answers 404.
- **Privacy.** With fewer than 3 cards sharing usage the answer is `available: false` with a one-line reason, so a few players can't be told apart
  (`LeaderboardStore.UsageMinCards`). Hidden cards are counted (nothing names them).
- **Double counting.** A card stored under two card-server ids on one matchmaker counts once (its larger record). Only cards refreshed within the
  last 30 days are counted (`LeaderboardStore.UsageMaxAge`), so a player who moved to another matchmaker is not counted on both for long.
- **All servers.** A Client asks each matchmaker on its master list for `/leaderboard/usage` and adds the answers. A player who played on two servers
  inside the 30-day window can appear in both.
