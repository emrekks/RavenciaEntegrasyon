# Ravencia Marketplace Hub

Reply to the user in Turkish: answers, summaries, closing reports and tool descriptions alike.

## Stack
- .NET 10 API and Worker (`src/MarketplaceHub.*`), EF Core with Npgsql on PostgreSQL. Migrations live in
  `src/MarketplaceHub.Infrastructure/Persistence/Migrations`.
- Web: `src/MarketplaceHub.Web`, React 19, TypeScript, Vite, TanStack Query, vitest.
- Live: Hostinger KVM 4 `187.126.24.163` (since 3 Nov 2026; AWS `63.180.140.51` retired), Docker containers `marketplacehub-api-<n>` (the number grows with every full deploy since the API rollover, OPS-006; find it by the Compose label `com.docker.compose.service=api`, newest running copy), `-worker-1` and `-worker-2` (`MARKETPLACEHUB_WORKER_REPLICAS=2`), `-caddy-1`, `-postgres-1`.

## Inspect before deciding (owner, 16 Dec 2026)
- Never state how the panel behaves today, choose a design or brief an agent from a skim or from memory. First read the
  code path to its end and try it on live, read-only: open, hover, click, tick, measure; never Kaydet or Gönder.
- What was not checked is reported as not checked, never as a fact. Check every path, name and number before giving it to
  the owner: a command he runs, a trend (same time window, not a running average), a cause.
- After a UI change measure its neighbours too (the other columns, the same cell at other widths, the header above it),
  not only the part that changed, and each change on live by itself.

## Checks
- Backend: `dotnet build MarketplaceHub.sln`, `dotnet test tests/MarketplaceHub.Application.Tests`,
  `dotnet format MarketplaceHub.sln --verify-no-changes --include <files>`.
- Web (in `src/MarketplaceHub.Web`): `npm run typecheck` (it is `tsc -b` on TypeScript 7 via the `typescript-7` alias; eslint and scripts stay on `typescript` 6; `tsc -p .` misses project references),
  `npx vitest run <dir>`, `npm run lint`, `npm run build`, `npm run check:bundle`.
- Run the tests again after merging `origin/main`: another session's commits can break a test that passed before.
- PostgreSQL tests are skipped without `MARKETPLACEHUB_TEST_CONNECTION`; run those of the classes you touched with
  `bash .claude/scripts/test-pg.sh <ClassName> [...]` (or `--filter "<expr>"`): a throwaway cluster from the installed
  PostgreSQL binaries on a free 127.0.0.1 port, deleted afterwards; no Docker, never the system service.
- In a worktree run `bash .claude/scripts/link-web-deps.sh` instead of `npm ci`: it links `node_modules` (a junction)
  to a shared install of the same lockfile. Delete such a worktree with `git worktree remove` or `rm -rf`, never
  PowerShell `Remove-Item -Recurse` (it follows the junction).
- Locally run only what the change touches: `npm run typecheck`, `npx vitest run <changed dirs>`, `npx eslint <changed
  files>`; backend: build plus the affected tests. Validate runs the full build, bundle check, lint and test suites;
  run those locally only when the change touches build config, `package*.json`, shared test setup or many areas.

## Shipping (`/ship`)
- Ship a finished change yourself; do not wait for the user to type `/ship`. One path: commit on a `codex/<topic>`
  branch, then dispatch GitHub's `ship.yml` with `gh workflow run ship.yml --ref main -f topic=<topic>`, or let
  `ship.sh` do it (`bash "$(git rev-parse --show-toplevel)/.claude/skills/ship/ship.sh" <topic>`, from your worktree, in
  the background): it runs `check:fast`, pushes `codex/<topic>`, dispatches the workflow for that sha, follows the run
  and prints its result lines (`.claude/skills/ship/SKILL.md`). Run it once; never a hand-written retry loop.
- The workflow is the one queue for `main` (`.github/ship/queue.sh`, `ship-queue/*` and `ship-lock/*` refs): it waits for
  Validate on `codex/<topic>`, merges a moved `main` itself and validates that merge, pushes `main` only when `main` is
  its ancestor, waits for Deploy, then runs the live image check.
- Ship runs that wait together go to `main` as one train automatically (one Validate, one push, one Deploy;
  `.github/ship/train.sh`, up to `SHIP_TRAIN_MAX`, default 10), so never hand-build a train branch; `SHIP_TRAIN=0` ships alone.
  While it validates, the train pauses (cancels) the still-running branch Validates of the ships it carries, and starts them
  again if it turns red or starts a late round. A `cancelled` branch Validate of a waiting ship is therefore normal: do not
  rerun it and do not ship again. `SHIP_TRAIN_PAUSE=0` (repository variable) switches it off.
- `SHIP_LOCAL=1` (also the automatic fallback when `gh` cannot dispatch) ships from this computer, still taking the same
  GitHub queue before `main`. Use it only when a Ship run stopped on a conflict only in generated files.
- Commit messages in English, no attribution lines.
- Never force-push, and never push to `main` outside the queue: that makes every other ship fail with "main moved".
- Live means the images reach the sha (the ship's `live:` line, or `docker inspect`). A web-only release (nothing but
  `src/MarketplaceHub.Web/`, `deploy/caddy/`, `.claude/`, `docs/` or root `*.md` changed since the running release)
  rebuilds and restarts only caddy: api and worker keep running their image, also tagged with the new sha, and
  the ship reports it live once caddy runs the sha.
- Batch small UI requests that arrive close together into one ship instead of one ship each (separate ships that queue
  together still go as one train).
- A branch with a user-visible change adds its release note under `src/MarketplaceHub.Web/release-notes/` (`yyyy-mm-dd-topic.md`, one to
  three short Turkish lines for the owner, rules in its README.md); the "Yeni Sürüm Hazır" card lists the notes a tab has not seen.
  Validate's `check:release-note` fails a `codex/*` branch that changes web source the owner sees without a new note; the escape for
  internal refactors is a `Release note: none` line in a commit message.
- The host runs around the clock (no nightly stop since 27 October 2026) and a validated push deploys at any hour. If the
  host was stopped by hand, ship what was pushed meanwhile with `gh workflow run deploy.yml --ref main` once it is up.
- Several sessions commit in this checkout and on `main` at once. Work in a worktree under `.claude/worktrees/` and
  never commit, revert or stash another session's uncommitted files.

## Cloud sessions (`CLAUDE_CODE_REMOTE=true`)
- Work in the session's own clone: no worktree, no `link-web-deps.sh`. The SessionStart hook
  (`.claude/scripts/cloud-session-start.sh`) runs `npm ci`, restores NuGet, starts PostgreSQL 18 on 127.0.0.1:55432 and
  sets `MARKETPLACEHUB_TEST_CONNECTION`; its output at session start says what is ready and what failed.
- Never push `main` and never run `ship.sh`: push only your own `codex/<topic>` branch (Validate runs on it) and name the
  branch in your report; the manager reviews and ships it. A pre-push hook in the clone refuses `main`.
- Only the manager session ships: it alone runs `ship.yml` (workflow dispatch or a `ship/<topic>` push) or `ship.sh`
  (which dispatches `ship.yml`), after an independent review of the branch. A working session never triggers a ship, not even for its own branch.
- No live access there: no `/prod-sql`, `/prod-logs` or ssh. The manager checks live (`live-check.yml` or the local skills).
- Tests as above, only what the change touches. With `MARKETPLACEHUB_TEST_CONNECTION` set a bare `dotnet test` runs every
  PostgreSQL test too, so always pass `--filter` (e.g. `"Category=PostgreSql&FullyQualifiedName~.<Class>."`); `test-pg.sh`
  is for local machines (in the cloud it would pick the VM's PostgreSQL 16).

## Live server
- Read-only, always: SQL inside `BEGIN READ ONLY … ROLLBACK` (`/prod-sql`), `docker inspect` and `docker logs`.
  Never restart, edit or write anything on the server.
- Container state, the running sha and logs: `/prod-logs` (`status`, `logs <service> --since --grep`, `errors`)
  instead of hand-written ssh commands.
- A fix is not fixed until it is checked on live. Numbers shown to the user (reports, costs) are compared with
  read-only SQL first; a wrong number on screen is worse than a missing one.

## Repository hygiene
- The owner wants git and the server clean like a shipped SaaS product. Git holds code, migrations, tests (Validate
  runs them before every deploy), deploy files and the lasting docs only: `docs/ISLEYIS-KILAVUZU.md` (the
  index; its chapters are `docs/kilavuz/NN-konu.md`, and tests pin their facts to the code), `docs/CI-CD-DEPLOY.md`, `docs/RUNBOOK-*.md`, `docs/SAKLAMA-SURELERI.md`, `docs/GELISTIRME.md` (the developer setup; never named README: GitHub would render it on the front page), and the sources code cites (`docs/KARGO-TARIFELERI-2026.md` with
  `docs/kargo-tarifeleri/`, `docs/*-ENTEGRASYON-PLANI.md`, `docs/PAZARYERI-VERI-CEKIMI-PLANI.md`,
  `docs/EFATURA-MUKELLEF-SORGUSU.md`), and the web's release notes (`src/MarketplaceHub.Web/release-notes/`, product text).
- Never commit reports, handoff notes, scans, audits, one-task plans, HTML proposal or check pages, screenshots, logs or
  test output: write them to the scratchpad, or to `.local-docs/` in the main checkout (gitignored) when they must
  outlast the session.
- Images carry only the published API/worker (`/app`) and the web's `dist` (`/srv`): no tests, docs, `.claude/`, source
  or source maps. `.dockerignore` and Validate's image checks enforce it; a new top-level folder goes into
  `.dockerignore` unless the build needs it.
- The server checkout is meant to be sparse: deploy needs the root build files, `deploy/`, `skills/`, `src/` and the
  test project's `.csproj` + `packages.lock.json` only.

## Docs stay current
- The lasting docs describe the panel as it is today: `docs/ISLEYIS-KILAVUZU.md` with `docs/kilavuz/`, `docs/CI-CD-DEPLOY.md`,
  `docs/RUNBOOK-*.md`, `docs/GELISTIRME.md` and the `marketplace-docs` skill.
- When a change alters a screen, a rule, a flow, a job, a setting or a deploy step, the same commit updates the matching
  doc: it fills in what is missing and corrects what is wrong.
- A doc that nobody uses any more is removed together with the references to it.
- Write what is true now. No history, no plans, no "yakında". Unknown stays unknown.

## Domain notes
- Marketplace API facts (limits, date windows, page sizes, time zones, endpoints, statuses, quirks) are in
  `/marketplace-docs`, one file per marketplace. Read it before searching the web or changing an adapter, a sync
  window or a quota, and add what you learn there with its source. For anything it lacks, grep the offline official
  docs it points to (`C:/Users/emrek/OneDrive/Belgeler/Ravencia-API-Docs/`) before the web. Trendyol: v2 services.
- Npgsql `timestamptz` accepts offset 0 only: `.ToUniversalTime()` before saving or querying.
- Hepsiburada writes Istanbul local times; its query times are Istanbul local too (`HepsiburadaJsonMapper.QueryTime`).
- Never infer a marketplace state from a missing field (no invoice link is not "not invoiced"); unknown stays unknown.
- Trendyol cross-border storefront orders (SA, AZ, BG, RO, GR, AE) ship to Trendyol's Istanbul export depot; they
  count in their storefront's country, not in Istanbul.
- A product model (`catalog.product_models`) is BRAND + MODEL CODE: the same code under another brand is another model.
  Its eight fields (name, description, VAT, desi, delivery days, warranty, brand, category) belong to the model; every
  colour and variant takes them from it (`ModelMirror`, `EffectiveCatalog`). An import never changes an existing model;
  deploy, startup and nightly passes never write these fields, they only warn.
- Invoice link (`MarketplaceInvoiceLinkPolicy`): Trendyol, Hepsiburada and Shopify get E-Faturam's permanent URL; n11,
  Pazarama and PTT AVM the panel's `.../invoice.pdf` link. A missing provider link stops the delivery, no fallback.

## UI
- Controls 36 px high; radii 7 / 12 / 14 px; labels in Title Case.
- The global `button` rule sets `min-height: 44px`; reset it (`min-height: 0`) on compact controls.
- Check UI in your own browser tab and close it afterwards; never type credentials or passwords into a form.
- Owner's shared rules (8 Nov 2026), on every screen:
  - One line when it fits: filter fields with Temizle/Filtrele, button groups and card sub-lines do not wrap while
    there is room.
  - A field dropdown opens exactly as wide as its bar, left edges aligned; wider only when its longest option needs it
    (no fixed 200 px minimum, 10 Nov).
  - Checkboxes are round (16 px, purple with a white tick); radios are round dots.
  - No dead gaps: cards take their content height; a page grid gives the leftover height to the list.
  - Summary cards go six in a row only where every text fits on one line, else three by two.
  - Windows are wide enough for their content; nothing inside wraps needlessly.
- Dead CSS: remove only the dead selector from a list or `:not()`, never the whole rule, and compare computed styles on
  live before and after the ship.
