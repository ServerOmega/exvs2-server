# Log retention

Two layers:

1. **The server's own files** (`Logs/`): the server deletes log files older than `CardServerConfig.Logs.RetentionDays` itself (see ONLINE_MATCHMAKING.md "Log retention"). Nothing to install.
2. **The VPS's system logs** (the journal and `/var/log/syslog`): the server cannot touch these (it runs sandboxed). On the matchmaker VPSes they were the real space users:
   the matchmaker writes to the journal, and rsyslog wrote a second copy of every line to `/var/log/syslog`, which is rotated only weekly.
   `apply.sh` fixes that with three drop-ins (journald cap of 14 days and 1 GB, no syslog copy of `exvs2-*` lines, daily syslog rotation capped at 200 MB).

`bash apply.sh` shows what it would do. `bash apply.sh --apply` does it (add `--purge-old-syslog` to also delete the old rotated syslog files).
