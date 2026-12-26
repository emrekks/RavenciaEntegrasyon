---
name: prod-logs
description: Reads the live Hostinger server without changing anything - which image and sha each container (the api, worker, caddy and postgres services; named marketplacehub-<service>-<n>) runs, its state and health, its recent logs filtered by time or a pattern, and the host itself (disk, timers, failed units, backup sets, CrowdSec). Use to check a deploy reached live, to see why a job or request failed, or to look for errors after a change.
argument-hint: "[status | images | host [--since 6h] | logs <api|worker|caddy|postgres> [--since 30m] [--tail N] [--grep REGEX] | errors [--since 30m] | journal <service> [--since 30m] [--grep REGEX] | top-queries [N]]"
---

# Read-only logs and state on live

The live server is read-only for us: never restart, edit or write anything there. The script logs in as the read-only
`ravencia-ro` user (key `~/.ssh/ravencia_ro`, address from the private repository `emrekks/ravencia-ozel` through `gh`), whose server-side command only runs fixed
`docker ps`, `docker inspect`, `docker logs` and `journalctl` reads. For data, use `/prod-sql` instead.

```bash
# Image (sha tag), state, health, start time and restart count of every container:
bash "$CLAUDE_PROJECT_DIR/.claude/skills/prod-logs/run.sh" status

# The image of the running caddy, api and worker, one line each (what ship.sh and the Ship workflow compare with the sha):
bash "$CLAUDE_PROJECT_DIR/.claude/skills/prod-logs/run.sh" images

# The host: disk, ravencia-* timers and their journal, failed units, backup sets with sizes, CrowdSec
# simulation state, alerts, decisions and parsed lines (--since applies to the journal part, default 6h):
bash "$CLAUDE_PROJECT_DIR/.claude/skills/prod-logs/run.sh" host --since 12h

# One container's logs; --since takes 30m, 2h or an ISO time, --grep an extended regex (case-insensitive):
bash "$CLAUDE_PROJECT_DIR/.claude/skills/prod-logs/run.sh" logs worker --since 2h --grep 'Trendyol|cursor'
bash "$CLAUDE_PROJECT_DIR/.claude/skills/prod-logs/run.sh" logs api --tail 200

# Error and Fatal lines from api and worker together, each cut to 500 characters:
bash "$CLAUDE_PROJECT_DIR/.claude/skills/prod-logs/run.sh" errors --since 1h

# The journald copy (kept across deploys, 30 days); Caddy access log lines are JSON:
bash "$CLAUDE_PROJECT_DIR/.claude/skills/prod-logs/run.sh" journal caddy --since 2h --grep "\"status\":5"

# The slowest statements by total time from pg_stat_statements (says so while the extension is not installed; needs the
# server's ravencia-ro reinstalled after 16 Nov 2026, docs/RUNBOOK-GERI-ALMA.md section 8):
bash "$CLAUDE_PROJECT_DIR/.claude/skills/prod-logs/run.sh" top-queries 20
```

- Logs are Serilog compact JSON: `@t` time, `@m` message, `@l` level (left out for Information), `@x` exception.
  `--grep '"@l":"Warning"'` finds warnings; `--grep 'TRENDYOL_ORDER_SYNC'` follows one job type.
- Output is capped at the last 400 lines (80 per service for `errors`, its copies merged); narrow with `--since` or `--grep`.
  `errors` and `host` take only `--since`, `journal` no `--tail`; another option is refused (for a pattern: `logs --grep`).
  `status` and `images` take no option and `top-queries` only its number; anything more is refused too, never dropped.
  A pattern has at most 500 bytes, 60 seconds and 1 GiB of memory; a longer, slower or broken one fails with a message.
  To count over a long window (a day of Caddy access lines is ~10000), `logs` and `journal` take `--max N` (at most
  20000; needs the server's ravencia-ro reinstalled after 7 Dec 2026, `bash deploy/scripts/install-readonly-access.sh`).
- `logs`, `errors`, `journal` and `images` find a service's containers by their Compose labels, not by the `-1` name
  (a release may run two api copies side by side, `docs/RUNBOOK-GERI-ALMA.md` section 10); with one container the output
  is what the name gave. Needs the server's ravencia-ro reinstalled after 9 Dec 2026 (same script as above).
- The `sql` rules and what a changed `ravencia-ro` needs on the server: `docs/CI-CD-DEPLOY.md` (Salt okunur erişim).
- `host` also shows load, memory, the CPU split (user, system, I/O wait, steal) and every container's CPU, memory,
  network and block IO (same reinstall).
- A deploy is live only when `status` shows the shipped sha on api, worker and caddy, or, for a web-only release
  (only web/edge files changed, `deploy/scripts/release-scope.sh`), on caddy while api and worker keep the older
  release they ran (their image is the same; its new tag is not on the containers).
- Log lines can hold customer data (names, addresses, phones): quote ids, states and error messages to the user,
  not personal fields.
