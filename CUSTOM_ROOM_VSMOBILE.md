# Official VS.Mobile Custom Match rooms vs our implementation

Research only (2026-11-17, America/Los_Angeles). No deploys, no pushes, no PC/VPS changes. Compared against `CUSTOM_ROOM_OPTIONS.md` and the Rooms web UI in this worktree (`WebUIInfinite/Client/Pages/Rooms.razor`, `RoomsRequests.cs`, `CustomRoomStore`).

**Confidence:** H = official page or a screenshot of the live VS.Mobile form, M = contemporary player guide that cites official help and the author's own create-room screen, L = wiki / older-title official page / inference. Uncertain items are marked; nothing below is invented to fill a gap.

This answers whether the official **ガンダムVS.モバイル** (VS.Mobile) site was used as a reference. The earlier options write-up was from the vsac29 LM/cab binary and our server fields only. Official IB help is still live on `web.vsmobile.jp` and disagrees with several of our labels, ranges, and missing form controls.

---

## 1. Sources (by game version)

### Infinite Boost (current official Custom Match) — primary

Custom Match replaced Overboost-era Private Match in a VS.Mobile site update on **2025-07-30 07:00 JST**. Private rooms gained fes-rule settings; official-run public rooms were added.

| Source | Version / date | URL |
|---|---|---|
| VS.Mobile help: カスタムマッチ index | IB, live 2026-11-17 | https://web.vsmobile.jp/exvs2ib/help/arcade/match/index |
| VS.Mobile help: ルーム作成 | IB, live 2026-11-17 | https://web.vsmobile.jp/exvs2ib/help/arcade/match/create/index |
| VS.Mobile help: ルーム参加について | IB, live 2026-11-17 | https://web.vsmobile.jp/exvs2ib/help/arcade/match/join/index |
| VS.Mobile help: マッチングについて | IB, live 2026-11-17 | https://web.vsmobile.jp/exvs2ib/help/arcade/match/detail/index |
| VS.Mobile help: パブリックルーム | IB, live 2026-11-17 | https://web.vsmobile.jp/exvs2ib/help/arcade/match/public/index |
| VS.Mobile help: プライベートルーム | IB, live 2026-11-17 | https://web.vsmobile.jp/exvs2ib/help/arcade/match/private/index |
| VS.Mobile help: ルーム検索 | IB, live 2026-11-17 | https://web.vsmobile.jp/exvs2ib/help/arcade/match/search/index |
| VS.Mobile help: ルームボード | IB, live 2026-11-17 | https://web.vsmobile.jp/exvs2ib/help/arcade/match/board/index |
| VS.Mobile help: カスタムマッチ戦績 | IB, live 2026-11-17 | https://web.vsmobile.jp/exvs2ib/help/arcade/battlerecord/match/index |
| VS.Mobile news #12 (Custom Match added) | 2025-07-29 posted, update 2025-07-30 | https://web.vsmobile.jp/exvs2ib/news/detail/12 |
| VS.Mobile news #16 (public-room hours) | IB; indexed text, page 403 this turn | https://web.vsmobile.jp/exvs2ib/news/detail/16 |
| Official IB arcade: オンライン対戦 | IB, live 2026-11-17 | https://gundam-vs.jp/extreme/ac2ib/howto/game_mode/online/ |
| Official IB arcade: モード/メニューのリニューアル | IB, live 2026-11-17 | https://gundam-vs.jp/extreme/ac2ib/features/renewal/mode_menu/ |
| Official IB arcade: ライブモニター | IB, live 2026-11-17 | https://gundam-vs.jp/extreme/ac2ib/howto/others/live_monitor/ |
| Official IB arcade: Bandai Namco Passport / VS.Mobile | IB, live 2026-11-17 | https://gundam-vs.jp/extreme/ac2ib/howto/others/card_mobile/ |
| ガンダム勢のブログ: ルームの作り方 (author's paid-member create form + official help) | IB, checked 2026-11-03 | https://gundam-exvs.online/exvs2ib-custom-match/ |
| Blog screenshot of the create form | IB, 2026-11-03 | https://gundam-exvs.online/wp-content/uploads/2026/11/exvs2ib-custom-match_02_room-create.jpg |
| Blog eyecatch of official help index | IB | https://gundam-exvs.online/wp-content/uploads/2026/11/exvs2ib-custom-match_01_eyecatch.jpg |
| IB wiki ゲームモード (player-written) | IB, last edit 2026-09-24 JST | https://w.atwiki.jp/exvs2infiniteboost/pages/137.html |
| IB wiki 用語集 (プラマ = プライベートルーム) | IB, last edit 2026-11-05 JST | https://w.atwiki.jp/exvs2infiniteboost/pages/172.html |
| VS.Mobile help: 有料/無料会員の違い | IB; 403 this turn, cited by the blog | https://web.vsmobile.jp/exvs2ib/help/mobile/regist/status/index |

Official help pages for **機体プリセット設定** and **ルーム解散** are listed on the Custom Match help index (visible in the eyecatch and the index page) but their exact sub-URLs were not confirmed this turn (guesses returned 403 or 404). Their rules below come from the create/join help pages plus the 2026-11-03 blog, which lists those help pages as sources.

Wayback Machine CDX queries for `web.vsmobile.jp` and `vsmobile.bandainamco-am.co.jp` failed (TLS / timeout) this turn. Live IB help was used instead. The older `vsmobile.bandainamco-am.co.jp` domain was not confirmed to still host these pages.

### XBoost / Overboost / EXVS2 (older Private Match) — historical only

These describe **プライベートマッチ**, before the IB rename. Several limits changed in IB; do not treat them as current unless noted.

| Source | Version / date | URL |
|---|---|---|
| Official XB arcade: プライベートマッチ | XB; full text was in the search index, live fetch 404 on 2026-11-17 | https://gundam-vs.jp/extreme/ac2xb/othersystem/privatematch/ |
| Overboost wiki: プライベートマッチ | OB, last edit 2024-11-22 JST | https://w.atwiki.jp/exvs2ob/pages/621.html |
| 電撃オンライン VS.Mobile / Private Match overview | EXVS2 article 2019-09-07, updated 2021-12-11 | https://dengekionline.com/articles/10583/ |

---

## 2. How official Custom Match works (IB)

Two room kinds, plus a later event/tournament slot:

* **パブリックルーム** — official, recurring, solo-only custom rooms. Players do not create these. Join from VS.Mobile or the live monitor / "カスタムマッチ検索". Requires **50 or more Class Match G battles** (solo + team combined). Hours from news #16 (M, page itself 403 this turn): weekdays **10:00–18:00**, weekends and holidays **10:00–14:00**. Help page (H): “様々なルールでのカスタムマッチが定期的に開催されています.” IB wiki (L) adds that hours vary by day and that rooms may be split by class band (P+V vs A+Ex) — unofficial, marked with “？”.
* **プライベートルーム** — a player (paid member) sets the rules and hosts. This is the create-room flow our web UI is standing in for.
* **イベントルーム / VS.オンライン大会** — official arcade site and IB wiki: event-only rooms; tournaments need pre-entry and awards, and take priority over custom match while entered (blog, from the VS.Mobile custom-match notice).

**Who can create / join (H, create + join help, card_mobile page):**

* Create: paid VS.Mobile members only, **15 rooms per calendar month**, counter resets at **00:00 on the 1st** (IB help; XB official page said 04:00 — IB text wins).
* The creator is **ルームマスター** and can approve join requests and dismiss the room.
* Join: free members allowed, via **ルーム検索** or **ルーム招待コード**. Participants may share the invite code with external tools.
* If the room is “承認あり”, the master must approve or the player cannot join.
* Dissolving a room does **not** refund the monthly create count (blog, citing official dismiss help, M). If the master unregisters the card or leaves the service, the room is dismissed and members are marked as left (blog, M).

**How players actually play (H, matching help + official arcade online page):**

1. Join the room on VS.Mobile or by touching a card on a live monitor that is searching custom rooms.
2. When the room's valid window starts, start an online match on a cab that can play online.
3. Choose the **same sortie type** as the room (ソロ出撃 / チーム出撃). Mix rooms exist; the official site also says **ミックスマッチ cannot be selected while you are already in a custom room**. IB wiki (L): after joining, the versus menu replaces ミックスマッチ with カスタムマッチ.
4. While “カスタムマッチで検索中” is shown, matching is among room members only.

Custom matching is **disabled** and ordinary online matching is used instead when (H, matching help):

* the room has fewer than **4** members
* enough players for a bout do not show up within a time limit (a win in ordinary matching restarts matching)
* オンラインイベント杯 is selected
* sortie type does not match the room (solo room + team sortie, or team room + solo sortie)
* in a team room, the partner is in a **different** room
* the cab/line is not set up for online play
* plus: unstable network; players in the **same shop** must start on cabs attached to the **same live monitor**

**Invite / room code (H / M):**

* Official name: **ルーム招待コード**. Shown on the VS.Mobile room page (and, in XB official / OB wiki, on the cab card-confirm / login screen, top right, once the room is active).
* Join by typing the code under プライベート → ルーム参加, or find a room that was created with “ルーム検索に公開する” = 公開.
* **Exact code length and alphabet were not stated** on any official IB page fetched this turn. Our server issues a **6-character** code from `23456789ABCDEFGHJKLMNPQRSTUVWXYZ`. Do not assume official codes are the same.

**Room board (H):** free-text messages among members. The master can restrict who may use it. Players can hide a specified player's messages.

**Records (mixed official wording, treat carefully):**

* Official arcade online page: custom-match results **do not affect class** and “戦績も記録されません” (meaning the usual class / ranked record).
* VS.Mobile has a **カスタムマッチ戦績** help page (“カスタムマッチでプレイした対戦戦績が閲覧できます”).
* Blog (M, citing official paid/free table and records help): unit proficiency **is** recorded; a paid-only custom-match record page covers the last 30 days; general battle history, point / suit-usage rankings, suit-vs-suit and tag records are **not**. Official help does not say whether win rate / class / grade move. IB wiki (L): player level is affected; class/grade and player badge are not; per-mode totals and per-battle history are available for custom.

---

## 3. Private-room creation options (IB)

There is **no free-text room name** on the official create form (not in official help, not in the blog's field list, not in the 2026-11-03 screenshot). Rooms are identified by invite code, settings, and search listing.

Field list from official create help (H) plus the author's create-room screen on 2026-11-03 (M). Screenshot (H of the visible top of the form) confirms the schedule block and the monthly counter.

| Official option | Allowed values (IB) | Conf. | Notes |
|---|---|---|---|
| Monthly create budget | 15 / month, paid only; reset 1st 00:00; dismiss does not refund | H / M | Shown as “今月はあと**15**回ルーム作成ができます。” |
| 開催日 | Today through **14 days** ahead | M | Screenshot: `2026/11/3(火)` dropdown |
| 開始時刻 | **07:00–22:xx**, **10-minute** steps; times earlier than now cannot be chosen | M / H of the footnote | Screenshot: hour `22` + minute `00`, footnote “※現在より前の時間は設定できません。” “22時台” means the 22:00 hour; the last minute value was not shown |
| 開催時間 (valid duration from start) | **1 hour / 3 hours / 5 hours** | H | Screenshot default visible: `1時間`. Not an open-ended “until reset” |
| 承認設定 | 承認なし / 承認あり | H | あり = master must accept the join |
| 出撃形式 | ソロ出撃 / チーム出撃 / **ミックス出撃** | H | Mix is an IB addition (not on the XB official page) |
| 参加人数 (max) | **4 / 8 / 16 / 32 / 64** | H | Minimum to actually custom-match is still 4 (matching help). 64 is IB; XB official listed 4/8/16/32 only |
| 参加制限 勝率 | “以上” and “以下”, **5% steps** | M (steps) / H (exists) | Official help: judged with the room's sortie type; **mix uses the higher of solo/team**. Master must themselves satisfy the limits they set. Checked at create and at join; later stat changes do not kick anyone |
| 参加制限 クラス | “以上” and “以下”, Pilot through Extreme | M / H | Same enforcement rules as win rate |
| 参加制限 グレード | “以上” and “以下” | M / H | Official IB classes have 10 grades per class (10 down to 1); Extreme also has グレード∞ (official arcade online page). How those map onto our `grade_id` 1–11 is **uncertain** |
| ルーム検索に公開する | 公開 / 非公開 | H | This is a **visibility flag on a private room**, not the same thing as official public rooms |
| フェスルール | ルールなし, **デュアルセレクト**, **アタックブースト**, **EXオーバーリミットバトル** | M (the four values on the 2026-11-03 form) / H (fes can be set) | IB wiki (L) also says custom match offers **3** fes rules (plus none). When a fes rule is set, unit restrictions follow the fes rule and cannot be edited, and リターンマッチ cannot be changed (blog, M) |
| リターンマッチ | 許可 / 禁止 | H | Locked when a fes rule is set (M) |
| ルームコメント | **11 presets**, no free text | H (examples + “など”) / M (count + more examples) | See §5. Not a free-text comment |
| 機体制限ルール | ルールなし / コスト / シリーズ / 機体 | H | Cost: 1500, 2000, 2500, 3000, **max 2**. Series: **max 5**. Units: **max 50**. “設定しない” = every unit usable |
| 機体プリセット | Up to **3** saved presets, each with a **プリセットコード** others can import | M | Official preset help page not fetched |
| Room name | — | H / M | **Not a create-form field** |
| Battle timer | — | H / L | Not on the VS.Mobile create form. IB wiki table: 制限時間変更 is **店内対戦 only**, not custom match |
| Random stage only | — | — | Not mentioned on any official or guide page found |
| Stage pick | — | — | Not found as a custom-room option |

### Screenshot text (create form, 2026-11-03, paid account)

From `exvs2ib-custom-match_02_room-create.jpg` (610×570, cropped to the schedule block):

* Header: カスタムマッチ
* Title: ルーム作成
* “今月はあと **15** 回ルーム作成ができます。”
* 開催日 → `2026/11/3(火)`
* 開始時刻 → `22` : `00`
* “※現在より前の時間は設定できません。”
* 開催時間 → `1時間`

The rest of the form (approval, mode, size, limits, fes, rematch, comment, unit rule) is below the crop; the blog transcribed those fields from the same screen but did not publish the lower portion.

Eyecatch of the official help index shows entries: パブリックルーム, ルーム作成, **機体プリセット設定**, **ルーム解散**.

### XB official Private Match (historical differences)

From the official XB arcade private-match page (indexed text; live 404 this turn):

* Sortie: solo or team only (no mix).
* Max players: 4 / 8 / 16 / 32 (no 64).
* Comment was called **ルームポリシー**, with **five** values: 気軽に対戦 / 真剣勝負 / 初級者向け / 中級者向け / 上級者向け. Note **気軽** (XB) vs IB help example **気楽に対戦**.
* Win rate used **総合戦績**; restriction was 勝率 and 階級 — grade was not listed.
* Monthly create reset at **04:00** on the 1st (IB help says **00:00**).
* Already in a room: cannot create or join another (XB). IB join help snippet fetched this turn did not repeat that sentence — **uncertain** whether IB still enforces one room at a time.
* Access-code login cannot use private match (XB).
* After a private-match bout, a dedicated result presentation plays; rematch can be enabled/disabled.
* Already-in-a-room and “cannot create while already joined” are useful design notes but need an IB confirmation.

---

## 4. Comment presets (11) — incomplete

Official IB create help (H) only gives examples, not the full list or IDs:

* 気楽に対戦
* 初心者限定

The 2026-11-03 create-room screen (M) is “11 kinds”, and the blog quotes three more examples:

* 誰でも歓迎
* 初心者同士楽しもう
* 機体練習

That is **five distinct strings**, IDs unknown. The other six texts were not published in any official page, guide, wiki, or screenshot found this turn. The LM string table keys `CUSTOM_MTCH_MSG_1..11` (see `CUSTOM_ROOM_OPTIONS.md`) are the right place to finish the list; they were **not** extracted in this research pass.

Do **not** reuse the five XB ルームポリシー strings as if they were the IB 11. Some may have been kept or reworded (気楽 vs 気軽), but that is unproven.

Our web UI currently labels these “Preset message {n}” / “定型メッセージ {n}” (`rooms_comment_n`).

---

## 5. Mapping table (VS.Mobile → our field)

Status: **match** = same meaning and comparable values; **mismatch** = we have the concept but different values, labels, or enforcement; **missing** = official has it, we do not; **extra** = we have it, official create form does not.

| VS.Mobile option | Our field / UI | Status | Detail |
|---|---|---|---|
| (no room name) | `Name` / tag_name, ≤36 UTF-8 bytes; empty = code | extra | Official has no name field. Cab HUD can still show tag_name; keeping an optional name is reasonable if labelled as cab-touch text, not an official setting |
| ルーム招待コード | `registration_code`, 6 chars from `23456789ABCDEFGHJKLMNPQRSTUVWXYZ` | uncertain / mismatch? | Official length/alphabet unknown. Our join box `MaxLength=7` |
| パブリックルーム (official hosted, solo, scheduled hours, 50-battle gate) | `tag_type` 4 “Public” as a player-created LM public slot | mismatch | Official public rooms are **not** player-created. Our “Public” is the LM's single public slot (`tag_type` 4), which is a different concept |
| ルーム検索に公開する (公開/非公開) | no search-visibility flag; `tag_type` 2 vs 4 is the closest stand-in | missing / mismatch | Official private rooms can still be searchable. We have no room-search UI and no publish flag |
| 開催日 (today..+14 days) | start/end as `HH:mm` **today only**, close at daily reset | mismatch | Cannot schedule tomorrow or later |
| 開始時刻 7:00–22:xx, 10-min steps | free time field, empty = now; no 7–22 cap, no 10-min snap | mismatch | Screenshot footnote about “not earlier than now” is only partially mirrored |
| 開催時間 1 / 3 / 5 hours from start | independent end time, empty = daily reset | mismatch | Official duration is a short fixed window, not “until reset” |
| 承認設定 なし/あり | no approval workflow | missing | Joins are immediate |
| 出撃形式 ソロ/チーム/ミックス | `matching_type` 1/2/3 | match | Labels differ: official ソロ出撃 / チーム出撃 / ミックス出撃; our JA is シャッフル / チーム / ミックス, EN “Solo (shuffle)” |
| 参加人数 4/8/16/32/64 | numeric 2–64, default **32** | mismatch | Official has no 2- or 3-player room and is a dropdown of those five sizes. Below 4, official custom matching will not start |
| 参加制限 勝率 (5% steps, enforced at create/join) | `win_rate` 0–100, 1% numeric; LM display only; web UI does **not** enforce win rate on join (`EnforceClassRange` is class only) | mismatch | Official enforces it. Default 0–100 is the same “no limit” idea as official with a full range |
| 参加制限 クラス Pilot–Extreme, enforced | `class_id` 1–4, web UI enforces on join | mismatch (label + enforcement source) | Our class 4 is labelled **Over / オーバー**. Official IB top class is **Extreme**. Game/LM still do not enforce the range (options doc, H); official VS.Mobile does. Mix rooms should judge the **higher** of solo/team (we may not) |
| 参加制限 グレード | `grade_id` 1–11 in the API, **not shown in the Rooms UI**, not enforced on join | missing (UI) / uncertain (IDs) | Official has a grade range picker. Mapping of 1–11 onto 10..1 and Extreme ∞ / LM “00” is uncertain |
| フェスルール: none + 3 named rules | `fes_rule_type` 0, 1–7, 10–14, 20–24 in the UI | mismatch | Official IB form only offers なし / デュアルセレクト / アタックブースト / EXオーバーリミットバトル. Likely maps: Dual=1, A-Boost=5; **EXオーバーリミットバトル → UNLIMIT (6) or another id is unproven**. Our extra SCORE/BURST/ASCORE/MUGEN/ONE/ONEXU values are protocol-legal (options doc) but not on the official site |
| リターンマッチ 許可/禁止 (locked if fes set) | `RevengeFlag`, under “Experimental (cab side)”, label リベンジ / Rematch, default off | mismatch | Official surfaces this as a normal create option, not an experimental cab flag. We do not lock it when fes is set |
| ルームコメント, 11 presets | `policy` / `Comment` 0–11 | match (count) / mismatch (labels) | Count matches. UI shows “Preset message n” instead of the official Japanese text. IDs for the five known strings are unknown |
| 機体制限ルール cost/series/unit lists | `rule_type` on/off only; selectable / blocklist **not sent** | missing / mismatch | Official actually restricts units. Our switch only changes the LM “unit setting rule” display (options doc, UI hint already says no list is sent) |
| 機体プリセット + プリセットコード (3) | none | missing | |
| ルームボード | none | missing | Optional for a private server |
| Paid member, 15/month, master dismiss | no paid gate; `MaxRoomsPerPilot` default **10**; owner can close | mismatch (intentionally, for a private server) | Official is 15 **creates** per month, not 10 concurrent rooms. XB (and possibly IB) also limited you to **one room at a time** |
| Join by code, search, or live monitor | join by our 6-char code; rooms then appear on the LM list; no VS.Mobile-style search | partial match | LM list/join is in place. No searchable public directory, no live-monitor search UI |
| Same-shop same-live-monitor rule; fallback to ordinary matching if &lt;4 or timeout | our matchmaker / per-room key (see other notes) | not compared in depth here | Official falls back to normal online matching; we should not silently assume the same |
| Battle timer, random stage | `Timer`, `RandomStageOnly` in Advanced | extra | Not official custom-room options. Wiki: timer change is 店内対戦 only. Keep them experimental and off by default |
| — | rooms close at daily reset | extra / mismatch | Official rooms last 1/3/5 hours from the chosen start, and can start up to 14 days later |

---

## 6. Suggested web UI changes

Concrete, in priority order. These are suggestions only (this task does not change the UI).

1. **Comment labels.** Replace “Preset message {n}” / “定型メッセージ {n}” with the official Japanese strings once `CUSTOM_MTCH_MSG_1..11` are dumped from the LM string table. Until then, do not guess IDs. The five known texts to expect in that table are 気楽に対戦, 初心者限定, 誰でも歓迎, 初心者同士楽しもう, 機体練習.
2. **Class 4 label.** Change Over / オーバー to **Extreme / エクストリーム** (official IB class name). Keep Pilot / Valiant / Ace.
3. **Mode labels.** JA: ソロ出撃 / チーム出撃 / ミックス出撃 (drop “シャッフル” as the primary solo label, or keep it only as a hint). EN: Solo / Team / Mix.
4. **Rematch.** Promote リターンマッチ out of the experimental panel, labels **許可 / 禁止** (default 許可, unless we have a reason to default off). Disable the control when a fes rule other than なし is selected.
5. **Fes rule dropdown.** Default / simple mode: only なし, デュアルセレクト (1), アタックブースト (5), and EXオーバーリミットバトル **once its id is confirmed**. Keep the other protocol values in an advanced list so we do not throw away cab-supported rules, but do not present them as official site options. Rename デュアル → デュアルセレクト, Aブースト / A-Boost → アタックブースト, and the confirmed over-limit id to EXオーバーリミットバトル.
6. **Max players.** Dropdown **4 / 8 / 16 / 32 / 64**, default 8 or 32 (official default was not on the cropped screenshot). Stop offering 2–3; official custom matching will not start below 4 anyway.
7. **Schedule.** Add 開催日 (today..+14), 開始時刻 snapped to 10 minutes, optional clamp 07:00–22:50 (or 22:00 — last minute uncertain), and 開催時間 **1 / 3 / 5 hours** that computes `end_date` from `start_date`. Keep “until daily reset” only as an explicit extra, not the default empty end.
8. **Win rate.** Step of **5**, labels 以上 / 以下 (or “Win rate from / to” with a 5% step). Optionally enforce on join the way official VS.Mobile does (the cab will not).
9. **Grade range.** Expose `GradeIdMin` / `GradeIdMax` on the form once the 1–11 ↔ 10..1 / ∞ mapping is confirmed from the LM. Do not invent labels before that.
10. **Visibility vs “Public”.** Do not call player-created `tag_type` 4 “パブリック” as if it were official public rooms. Label it as the **LM public slot** (or drop player-created public rooms). Add a separate “List in room search / ルーム検索に公開する” flag if/when a search page exists.
11. **Unit restrictions.** If we want official behaviour, add cost (max 2 of 1500/2000/2500/3000), series (max 5), and unit (max 50) pickers that actually fill `selectable_ms_id`, and turn `rule_type` on only when a list is set. The current ON switch with no list is misleading. Preset codes can wait.
12. **Approval, board, 15/month, paid-only create.** Optional for a private server. If we add approval, it should gate `join` until the owner accepts. A 15/month cap is official flavour, not required.
13. **Timer / random stage.** Leave in Advanced, keep the “not an official VS.Mobile option / untested” hint. Do not advertise them as custom-room settings from the site.
14. **Optional name.** Keep it, but hint “cab card-touch label (official VS.Mobile has no room name)”.
15. **Join copy.** Official term is ルーム招待コード as well as ルームコード. Either is fine; “招待コード” matches the site.

---

## 7. Not found / still uncertain

* Full 11 comment strings and their `CUSTOM_MTCH_MSG` IDs.
* Official invite-code length and alphabet (no official example published in the pages above).
* Exact last start time in the 22:00 hour (22:00 only vs 22:50).
* Which `fes_rule_type` is EXオーバーリミットバトル.
* `grade_id` mapping onto official grades 10–1 and Extreme ∞ / LM “Extreme 00”.
* Whether IB still forbids being in more than one room (documented for XB).
* Whether official public rooms are actually split by class band (wiki only, hedged).
* Official 機体プリセット設定 and ルーム解散 help bodies (URLs not confirmed; blog used as M).
* Wayback captures of older `vsmobile.bandainamco-am.co.jp` pages (CDX failed this turn).
* Timer, random-stage, and stage options as official custom-room settings — no evidence they exist there.

---

## 8. Bottom line

Official IB Custom Match is a **VS.Mobile (and live-monitor) room registry**: paid members schedule a 1/3/5-hour private room up to 14 days ahead, share an invite code or publish to search, optionally require approval, and can restrict who joins and which units may be used. The cab then matches only those members during the window.

Our implementation already has the important protocol fields the LM and cab understand (code, solo/team/mix, time window, class, win rate, fes, 11 comment IDs, rematch flag, unit-rule switch). The web UI does not yet follow the official form on **duration, player-count steps, comment text, Extreme vs Over, rematch placement, fes-rule subset, unit lists, search visibility, approval, or grade**. Those are the mismatches worth fixing if the Rooms page is meant to stand in for VS.Mobile.
