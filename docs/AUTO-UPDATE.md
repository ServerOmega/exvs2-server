# Auto-update for matchmaker servers (opt-in, 2026-12-13)

A Linux matchmaker can keep itself on the newest signed server release. It is **off by default**. Turning it on means
your server runs whatever the ServerOmega release owner publishes and signs, so only turn it on if you're fine with that.

## How it works

- A small systemd timer (exvs2-mm-update.timer) runs "Server-Infinite auto-update run" as its own short job every
  5 minutes. The running matchmaker never replaces itself.
- Once per CheckIntervalMinutes (default 60) the job reads the GitHub releases of ServerOmega/exvs2-server. It picks the
  newest release for your channel that is **strictly newer** than the build you run. It never installs the same
  version again and never goes back to an older one.
- It downloads exvs2-server-linux-x64.tar.gz, SHA256SUMS and SHA256SUMS.sig into /opt/exvs2-mm-update/staging and checks
  the signature first, then the archive's SHA-256. The signature check uses the public keys built into your
  installed build. A release that fails either check is refused and logged, and nothing is installed.
- It unpacks only the program files. Configuration and data are never written, moved or deleted. That covers
  Configurations/, appsettings*.json, ServerInfinite.db*, friends/tag/leaderboard files, custom_rooms.json,
  lm_pair_secret.txt, master_server*.key, Data/ (federation identity) and Logs/, which is the same keep list as deploy.sh.
- It waits until the server is idle: /status shows no match running, no matches, and nobody searching, for IdleSeconds
  (default 60) in a row. If you set QuietHoursUtc, it also waits for that window. While the server is busy it logs
  "waiting: server busy ..." and tries again on the next tick.
- It copies the current program files to /opt/exvs2-mm-update/previous, then runs the swap from that copy. This way the
  files of the process doing the swap never change under it.
- The swap stops exvs2-mm, moves the new files in (one rename per file), and starts exvs2-mm again. The new build must
  then answer http://127.0.0.1:28090/status with the new version (any answer if Status.Version is set to a custom
  non-version text), with the service active and still up 15 s later,
  within HealthTimeoutSeconds (default 90). If it doesn't, the previous files are put back and the old build is
  started again. A version that failed this way is never tried again on that server; the next newer release is.
- If the swap is interrupted (power loss, kill), the next run puts the previous build back before doing anything else.
- Everything is logged to the journal (journalctl -u exvs2-mm-update) and to /opt/exvs2-mm-update/update.log.

Downtime is the normal restart (a few seconds), and it only happens while nobody is in a match or searching.

## From the web UI

An operator who is signed in can open **Update**. It shows this server's version, the latest stable GitHub release, whether auto-update is on, and the last lines of the updater log. **Check now** reads the release list. **Update now** starts the same signed update the timer runs. It never installs an unsigned build. If players or matches are active, it asks first. Turning auto-update on or off writes `AutoUpdate.Enabled` in server.json, which is the switch the timer already reads.

## Turn it on (operators)

1. Be on a build that has auto-update and a server release key built in. "sudo /opt/exvs2-mm/Server-Infinite
   auto-update status" must show "trusted keys 1" (or more). Update by hand once to get there.
2. Add this block inside "CardServerConfig" in /opt/exvs2-mm/Configurations/server.json:

       "AutoUpdate": {
         "Enabled": true,
         "Channel": "stable",
         "CheckIntervalMinutes": 60,
         "QuietHoursUtc": "",
         "IdleSeconds": 60,
         "RequireNoSearching": true,
         "MaxWaitMinutes": 4,
         "HealthTimeoutSeconds": 90,
         "StatusUrl": "",
         "ServiceName": "exvs2-mm"
       }

   Only "Enabled": true is required; everything else above shows the defaults. Settings:
   - Channel: "stable" for normal releases only, or "prerelease" to also take pre-releases.
   - QuietHoursUtc: an optional install window in UTC, like "10:00-13:00" (2-5 AM Pacific standard time). It may wrap past midnight.
   - FeedUrl: leave it out to use https://api.github.com/repos/ServerOmega/exvs2-server/releases.
   - StatusUrl: leave it blank for http://127.0.0.1:28090/status. Change it only if your server listens elsewhere.
     Status.PublicStatus must stay on (the default), because the updater reads /status.
3. Install and start the timer. deploy.sh copies the two unit files from tools/vps; copy them by hand if you deploy another way:

       sudo cp exvs2-mm-update.service exvs2-mm-update.timer /etc/systemd/system/
       sudo systemctl daemon-reload
       sudo systemctl enable --now exvs2-mm-update.timer

4. Check it: "sudo systemctl start exvs2-mm-update.service; journalctl -u exvs2-mm-update -n 30". To check the feed at
   once, run "sudo /opt/exvs2-mm/Server-Infinite auto-update run --check-now".

The units assume the deploy.sh layout: install in /opt/exvs2-mm, service exvs2-mm. For another layout, edit the
paths in exvs2-mm-update.service (--install-dir, --state-dir) and set ServiceName.

Turn it off with "Enabled": false or "sudo systemctl disable --now exvs2-mm-update.timer". No restart of the
matchmaker is needed either way, because the matchmaker itself doesn't read these settings.

To go back by hand to the build before the last update: stop exvs2-mm, copy /opt/exvs2-mm-update/previous/* over
/opt/exvs2-mm (it holds program files only), and start exvs2-mm.

## Publishing a signed server release (release owner, on the Windows PC)

The private key never leaves your PC, and nothing here uploads by itself.

1. Already done (2026-12-13): server releases are signed with the Client release keys, so the public halves of Client
   key 1 and the spare key 2 are in config/release/server-release-public-keys.txt. Builds made from that commit trust
   them. Servers must run such a build, installed by hand once, before they can update themselves.
2. For each release, bump BuildInfo.SemVer in Server-Infinite/Matchmaking/BuildInfo.cs (for example 0.7.0 to 0.7.1), commit,
   and merge as usual. Servers compare this number, so every release needs a higher one.
3. Build and pack the committed ref:

       powershell -ExecutionPolicy Bypass -File tools\release\make-server-release.ps1 -Version 0.7.1

   This writes %USERPROFILE%\exvs2-server-release\0.7.1\exvs2-server-linux-x64.tar.gz. It refuses when the version
   doesn't match BuildInfo.SemVer or there is no key in the key file.
4. Sign it. This uses the same scheme as the Client's sign-release.ps1, and the key is passed only to openssl:

       powershell -ExecutionPolicy Bypass -File tools\release\sign-server-release.ps1 -Archive "%USERPROFILE%\exvs2-server-release\0.7.1\exvs2-server-linux-x64.tar.gz"

   By default -Key is the Client release key 1 (exvs2-release-key-1.pem in your release-keys folder), the same key
   that signs Client releases. It writes SHA256SUMS and SHA256SUMS.sig, checks the signature with the public key, and refuses a key that isn't in
   server-release-public-keys.txt. You can also pass -Key to make-server-release.ps1 to do steps 3 and 4 in one go.
5. Optional: run "Server-Infinite auto-update verify <folder>" with a build that has the key. It runs the same checks a server does.
6. Publish: "gh release create v0.7.1 --repo ServerOmega/exvs2-server --target <commit> --title "Matchmaker 0.7.1"
   <archive> SHA256SUMS SHA256SUMS.sig". The script prints this line. Add --prerelease for a pre-release, which only
   "prerelease" channel servers take. Servers pick it up within CheckIntervalMinutes.

Release assets must be named exactly exvs2-server-linux-x64.tar.gz (and/or exvs2-server-linux-arm64.tar.gz),
SHA256SUMS and SHA256SUMS.sig. A release may also carry exvs2-server-win-x64.zip and exvs2-server-win-arm64.zip for manual
installs on Windows: they go into the same SHA256SUMS (one signature covers every asset) and the Linux updater ignores them.
make-server-release.ps1 builds all four by default (-Rid picks some), and sign-server-release.ps1 takes them all in one go. Tags may be v0.7.1, server-v0.7.1 or 0.7.1.

## Signing key

Server releases are signed with the **EXVS2 Client release keys**: key 1 signs, and key 2 is the spare for rotation
(Justin decided this on 2026-12-13). These are the same public keys the released Client updater trusts. Their public
halves are in config/release/server-release-public-keys.txt, and servers trust only keys compiled in from that file
(or -p:ServerReleasePublicKeys=KEY1,KEY2 at build time). A feed can't bring its own key. If the Client keys ever
rotate, update this file the same way and ship that build before signing with the new key.

The format is the same as the Client's: ECDSA P-256 / SHA-256 over the exact SHA256SUMS bytes, and SHA256SUMS.sig is
"exvs2-sig-v1 " plus base64 of the raw r||s signature. With no key built in, the updater logs "no server release
signing key" and installs nothing.

Because the same key signs both, a leaked Client release key would also let someone sign server releases. Keep it
protected the way the Client key walkthrough describes.

## Commands

    Server-Infinite auto-update run    [--install-dir DIR] [--state-dir DIR] [--check-now]
    Server-Infinite auto-update status [--install-dir DIR] [--state-dir DIR]
    Server-Infinite auto-update verify DIR [--rid linux-x64] [--public-key MFkw...]

The state directory defaults to the install directory with "-update" appended (/opt/exvs2-mm-update). It holds
state.json (last check, staged version, failed versions, history), staging/, previous/ and update.log.

## One-click install and rollback from the web UI (2026-12-17)

See docs/SERVER-ACCOUNTS.md, "Managing the server from the web UI". The root helper is exvs2-mm-update-request.path/.service.
Like an install, a rollback never replaces the files of the program doing it: the helper copies the running build to
/opt/exvs2-mm-update/previous-next/ and runs the swap from that copy (`auto-update rollback-apply`). Files are replaced by
writing a temp file and renaming it over, and exvs2-mm is always started again, even when the swap fails (then the
current build is put back).
