---
name: prod-sql
description: Runs read-only SQL against the live PostgreSQL (Hostinger server, docker marketplacehub-postgres-1, as the read-only role ravencia_ro) - wrapped in BEGIN READ ONLY ... ROLLBACK on a read-only session - and lists a table's real column names before a query is written. Use to check live data, sync cursors, jobs or report numbers.
argument-hint: "[-x] [--columns schema.table | -c \"SQL\" | file.sql]"
---

# Read-only SQL on live

The live server is read-only for us: never change anything there. This script only reads.

```bash
# The real column names of a table first: EF names them in PascalCase and they must be quoted ("OrderNumber").
bash "$CLAUDE_PROJECT_DIR/.claude/skills/prod-sql/run.sh" --columns sales.return_claims

# One query, or several in a file (label a result with SELECT 'label'):
bash "$CLAUDE_PROJECT_DIR/.claude/skills/prod-sql/run.sh" -c 'SELECT "Status", count(*) FROM integration.jobs GROUP BY 1'
bash "$CLAUDE_PROJECT_DIR/.claude/skills/prod-sql/run.sh" path/to/query.sql

# Expanded rows (one column per line), before any of the forms above:
bash "$CLAUDE_PROJECT_DIR/.claude/skills/prod-sql/run.sh" -x -c 'SELECT * FROM sales.orders LIMIT 1'
```

- The SQL runs inside `BEGIN READ ONLY; … ROLLBACK;` on a session opened with `default_transaction_read_only=on`,
  so a stray write fails instead of applying. Do not add `BEGIN`, `COMMIT` or `ROLLBACK` yourself.
- The script logs in as the read-only `ravencia-ro` user (key `~/.ssh/ravencia_ro`, address from the private repository `emrekks/ravencia-ozel` through `gh`); the server adds the wrapper and
  refuses, before running anything (`deploy/scripts/readonly-entrypoint.sh`):
  - any backslash or backquote, inside strings too: no psql command at all (`\echo`, `\x`, `\d`; use `-x` and
    `SELECT 'label'`), write `[0-9]` instead of a backslash class;
  - a statement, the last one without `;` too, that does not start with SELECT / WITH / VALUES / TABLE / EXPLAIN / SHOW;
  - EXPLAIN of anything but SELECT / WITH / VALUES / TABLE;
  - INSERT, UPDATE, DELETE, MERGE, INTO or CREATE as a word inside a statement (`FOR UPDATE` and `FOR SHARE` too; quote a
    column or alias of that name);
  - functions with side effects or that wait (`set_config`, `nextval`, `pg_sleep`, advisory locks): of the `pg_` functions only
    the reading ones listed in `pg_read_functions` pass (`pg_size_pretty`, `pg_get_*`, `pg_stat_get_*` ...); a reading one
    missing there is added to that list. A name after a dot counts as a call, as in PostgreSQL (`(50::float8).pg_sleep`,
    `t.pg_sleep`), unless it is a catalog table or view (`pg_catalog.pg_class`). Functions of the application's schemas (`integration.take_rate_token`) are refused;
  - `/* */` comments (`--` is fine), `$` outside quotes (no dollar quoting), `U&` strings, an unclosed quote;
  - a request over 100 KiB.
- A statement times out after 60 seconds, the whole request after 120.
- An answer over 8 MiB is cut there, with a message and exit code 3: ask for fewer rows, or for counts.
- The first error stops the run; check the column names with `--columns` instead of guessing.
- Secret columns are not readable (password hashes, security stamps, TOTP secrets, recovery code digests, session and
  webhook token hashes, marketplace credentials, `iam.user_tokens."Value"`; `deploy/scripts/install-readonly-db-role.sh`).
  `SELECT *` on `iam.users`, `iam.user_security`, `iam.recovery_codes`, `iam.user_sessions`, `iam.user_tokens`,
  `integration.platform_credentials` or `integration.webhook_subscriptions` fails with "permission denied": name the
  columns (`--columns` lists only the readable ones).
- Useful tables: `sales.orders`, `sales.order_lines`, `sales.shipment_packages`, `sales.return_claims`,
  `integration.jobs`, `integration.job_attempts`, `integration.sync_cursors`, `integration.connection_sync_policies`,
  `integration.platform_connections`, `ops.operational_issues`, `sales.marketplace_finance_transactions`.
- Customer data (names, addresses, phones) stays on the server: select counts, ids and states, not personal fields.
