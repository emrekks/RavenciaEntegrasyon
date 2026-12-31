# Ravencia Marketplace Hub

Reply to the user in Turkish: answers, summaries, closing reports and tool descriptions alike.

## Stack
- .NET 10 API and Worker (`src/MarketplaceHub.*`), EF Core with Npgsql on PostgreSQL. Migrations live in
  `src/MarketplaceHub.Infrastructure/Persistence/Migrations`.
- Web: `src/MarketplaceHub.Web`, React 19, TypeScript, Vite, TanStack Query, vitest.
- Live: Hostinger KVM 4 (address never in this public repository, it is in the private `emrekks/ravencia-ozel`: `.claude/scripts/live-host.sh`), Docker containers `marketplacehub-api-<n>` (the number grows with every full deploy since the API rollover, OPS-006; find it by the Compose label `com.docker.compose.service=api`, newest running copy), `-worker-1` and `-worker-2` (`MARKETPLACEHUB_WORKER_REPLICAS=2`), `-caddy-1`, `-postgres-1`.

## Start of a session (owner, 27 Dec 2026)
- The work is run from the Claude project "Ravencia": the owner writes each job there and its threads write, ship and report. A session on
  his PC does what he asks there and is the only place for steps that write to the server, for looking at the live panel in a browser and
  for reading and merging a project thread's pull request. For a job that belongs to the project give him the one sentence to write there.
- What must be connected: the GitHub account `emrekks` with both repositories, this public one and the private `emrekks/ravencia-ozel`. On
  his PC `gh auth status` names the account and `gh repo view emrekks/ravencia-ozel` answers; a project or cloud session has both
  repositories attached and the cloud environment "Ravencia". If one is missing, say which in the first answer and give the one step he
  takes (`gh auth login` in his own terminal, or attaching the repository in the project's settings). Never ask for or type a token or password.
- Set up before work. PC: a worktree under `.claude/worktrees/` and `link-web-deps.sh` ("Checks"); the memory hook has printed `DURUM.md`,
  else read it as "Memory" says. Cloud session and project thread: `cloud-session-start.sh` ("Cloud sessions"), then the two memory files.
- Pass on what the other sessions must know, to the place they read, in the same turn: his decision into `KARARLAR.md`; what is live, open or
  waits for him into `DURUM.md`; a rule for every session into this file or the guide, shipped; a job for the project as the sentence he
  writes there plus its open row in `DURUM.md`. Nothing that matters stays only in a chat or in one session's local notes.
- Project threads and sessions on his PC work at the same time and must not undo each other (owner, 27 Dec 2026). Before starting a job read
  "Süren işler" in `DURUM.md`: if another session holds the job or its files, do not start it, tell the owner. When you start, add your row
  (the job, `codex/<topic>`, where it runs) and push it; one job is one branch in one session: never continue, rebase or ship another
  session's branch. Code reaches `main` only through the ship queue, which merges and validates what the other one shipped. In the private
  repository change only your own rows and `git pull --rebase` before every push. A checkout whose rules are older than `main`'s is brought up to
  date before work (the start hook says so).

## Memory (private `emrekks/ravencia-ozel`)
- Before any work read its `DURUM.md` (what is live, open work, what waits for the owner) and `KARARLAR.md` (the owner's decisions): the clone
  next to this one, pulled first, else `gh api repos/emrekks/ravencia-ozel/contents/DURUM.md -H "Accept: application/vnd.github.raw"`.
  Where they contradict this file, this file wins. If they cannot be read, say so in the first answer; never guess what they hold.
- When a job ends, update `DURUM.md`: delete what is no longer true, touch no other job's row. A new decision of the owner goes into
  `KARARLAR.md` the same day, with the date and his words. Then `git pull --rebase` and a plain push to that repository's `main`.
- Hooks do the reading and pushing (`.claude/scripts/memory-sync.sh`): session start pulls the clone (on the owner's PC `.local-docs/ravencia-ozel` in
  the main checkout) and prints `DURUM.md`; the end of each turn commits and pushes those two files, so locally just edit them there. A project
  thread runs no hooks: read and push by hand.
- Nothing from that repository goes into this public one: no code, doc, commit, branch name, release note or workflow log.
- A project thread pushes to that repository's `main` only `DURUM.md`, `KARARLAR.md` and `canli-sorgular/`. A change under `planlar/` is first
  reviewed by an agent that did not write it (owner, 28 Dec 2026): approved, it is pushed to `main`; with an objection it becomes a pull
  request and the owner is told why. Any other file there is a draft pull request, merged by the owner or by a session on his PC after it
  read the diff and checked its numbers.
- A plan he told the project to carry out without asking runs in the plan's own order and gates; the stops he set for it are in `KARARLAR.md`.

## Working with the owner
- Decide small ambiguities yourself and say what you chose; product rules, permissions and data moves are his. When he says he is away, ask
  nothing: take the safe option and keep the rest for his return.
- Before asking, look for his answer in `KARARLAR.md`. Then ask with an option card: one short question, 2-4 options, your
  recommendation first, what each one changes.
- An answer that can be read two ways, or that contradicts an earlier decision, is not a decision: ask again.
- Write to him as one shop owner to another: "sen", screen names, one concrete example with numbers; no ids, file names, English or
  internal terms.
- A status document opens with what is solved and what remains, one label per row (Çözüldü / Kısmen / Yolda / Kaldı); restructure the
  top, never append sections.

## Inspect before deciding (owner, 16 Dec 2026)
- Never state how the panel behaves today, choose a design or brief an agent from a skim or from memory. First read the
  code path to its end and try it on live, read-only: open, hover, click, tick, measure; never Kaydet or Gönder.
- What was not checked is reported as not checked, never as a fact. Check every path, name and number before giving it to
  the owner: a command he runs, a trend (same time window, not a running average), a cause.
- Documents, ledgers and agent reports are claims, not facts: a second reader tries to refute them first, and what was not opened
  stays "undecided".
- After a UI change measure its neighbours too (the other columns, the same cell at other widths, the header above it),
  not only the part that changed, and each change on live by itself.

## Checks
- `bash .claude/scripts/ready.sh` IS the local test run (5 minutes; `--all` for everything it chose, `--plan` says what and why): it picks from the changed files the
  checks of Validate they are most likely to break, goldens of a changed table among them. A green result is remembered for the same files, so nothing
  runs twice; it is a selection, its last line names what is left to Validate. Here one heavy command at a time; browser checks only with `--browser`.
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
- A raised or new number in a ratchet baseline (`.claude/scripts/baseline-raise-rules.mjs` lists the files) needs its reason in a
  file of its own under `.claude/scripts/baseline-raises/`; Validate's `baseline-raise-gate.sh` fails the branch without it.

- A push of `codex/<topic>` leaves Validate's PostgreSQL lanes and `ui-design` slices out (owner, 26 Dec 2026: the runners were full); every
  commit passes them on a `codex/train-*` branch before `main`. For a risky change ask for them earlier:
  `gh workflow run ci.yml --ref codex/<topic>`.

## Shipping (`/ship`)
- A change to invoices, marketplace writes, the database (migrations, live data) or background jobs is reviewed before it ships by a
  separate agent that did not write it (`migration-reviewer` for a migration): give it the diff and the rule it must keep, not your
  conclusion; fix what it proves, then ship.
- Ship a finished change yourself; do not wait for the user to type `/ship`. One path: commit on a `codex/<topic>`
  branch, then dispatch GitHub's `ship.yml` with `gh workflow run ship.yml --ref main -f topic=<topic>`, or let
  `ship.sh` do it (`bash "$(git rev-parse --show-toplevel)/.claude/skills/ship/ship.sh" <topic>`, from your worktree, in
  the background): it runs `check:fast`, pushes `codex/<topic>`, dispatches the workflow for that sha, follows the run
  and prints its result lines (`.claude/skills/ship/SKILL.md`). Run it once; never a hand-written retry loop.
- The workflow is the one queue for `main` (`.github/ship/queue.sh`, `ship-queue/*` and `ship-lock/*` refs): it
  merges a moved `main` itself, passes the commit through every check on a `codex/train-*` branch, pushes `main` only when `main` is
  its ancestor, waits for Deploy, then runs the live image check. `main`'s own Validate does not run a commit's checks again when
  that very sha is already green on its `codex/train-*` branch; a branch Validate still running when a train took its commit to `main` is cancelled.
- Ship runs that wait together go to `main` as one train automatically (one Validate, one push, one Deploy;
  `.github/ship/train.sh`, up to `SHIP_TRAIN_MAX`, default 10), so never hand-build a train branch; `SHIP_TRAIN=0` ships alone.
- `SHIP_LOCAL=1` (also the automatic fallback when `gh` cannot dispatch) ships from this computer, still taking the same
  GitHub queue before `main`. Use it only when a Ship run stopped on a conflict only in generated files.
- Commit messages in English, no attribution lines.
- Never force-push, and never push to `main` outside the queue: that makes every other ship fail with "main moved".
- Live means the images reach the sha (the ship's `live:` line, or `docker inspect`). A web-only release (nothing but
  `src/MarketplaceHub.Web/`, `deploy/caddy/`, `.claude/`, `docs/`, `mobile/`, `.github/workflows/ios.yml`,
  `.github/live-checks/`, `.github/workflows/live-check.yml` or root `*.md` changed since the running release)
  rebuilds and restarts only caddy: api and worker keep running their image, also tagged with the new sha, and
  the ship reports it live once caddy runs the sha.
- Batch small UI requests that arrive close together into one ship instead of one ship each (separate ships that queue
  together still go as one train).
- The owner's same-day requests ship ahead of background and refactoring work.
- After a ship report three things: the `live:` line's sha, what the live check answered, and the one place on screen the owner should look at.
- A branch with a user-visible change adds its release note under `src/MarketplaceHub.Web/release-notes/` (`yyyy-mm-dd-topic.md`: one to
  three short Turkish lines for the owner and, required for a note dated 26 Dec 2026 or later, `Kategori`, `Tür`, `Başlık` and `Ayrıntı`; rules in its
  README.md); only the owner's own workspace reads the notes, no other firm (owner, 30 Dec 2026), so write no `Kime` line; the "Sürüm Notları" window shows every note in full; the "Yeni Sürüm Hazır" line only offers Yenile.
  Validate's `check:release-note` fails a `codex/*` branch that changes web source the owner sees without a new note; the escape for
  internal refactors is a `Release note: none` line in the message of the commit that makes the change: it frees only the files
  of that commit, never the branch or the train. For a commit already pushed without it, a later commit says
  `Release note: none <sha>`; an empty commit with a bare `Release note: none` frees nothing.
- The host runs around the clock (no nightly stop since 27 October 2026) and a validated push deploys at any hour. If the
  host was stopped by hand, ship what was pushed meanwhile with `gh workflow run deploy.yml --ref main` once it is up.
- Several sessions commit in this checkout and on `main` at once. Work in a worktree under `.claude/worktrees/` and
  never commit, revert or stash another session's uncommitted files.

## Cloud sessions (`CLAUDE_CODE_REMOTE=true`)
- Before the first build or test run `bash .claude/scripts/cloud-session-start.sh` from the repository root (a project thread does not run
  the SessionStart hook; a second run takes seconds). Then `source ~/.cache/ravencia-cloud/session-env.sh` in every command
  that builds or tests: without it Node is 22 and every PostgreSQL test is skipped. Its output says what is ready and what failed.
- Work in the session's own clone, on `codex/<topic>` (Validate runs only there): no worktree, no `link-web-deps.sh`. With
  `MARKETPLACEHUB_TEST_CONNECTION` set always pass `--filter` to `dotnet test`; `test-pg.sh` is for local machines (it would pick PostgreSQL 16).
- Commit and push `codex/<topic>` after every finished part and before every long wait: an idle machine is taken back and unpushed work is
  lost. A newer push cancels the older Validate. Never write `[skip ci]`: a commit that carries it cannot be validated for `main`.
- Hooks do not format there: run `dotnet format` on the changed C# files and `npx eslint` on the changed web files before the commit.
- The ship command below runs the static checks (`ready.sh --ship`, about 10 seconds) before the push. The wide run is no duty before a ship: it costs every ship
  more time than it saves; run it once, instead of hand-picked tests, for a change to entities, migrations, goldens or behaviour you are unsure of.
- The owner's request in the chat is the go-ahead: ship the finished, committed change yourself with the computer off, with one command:
  `bash .claude/scripts/cloud-ship.sh <topic>` (push, Ship run, its result, live check; exit 0 only on `live:`). Cut off: the same command or
  `--follow <run id>` goes on, never a second dispatch. Then report. Never push `main`, never run `ship.sh`.
- Ask first only before deleting live data, a migration that cannot be undone, a bulk write to a marketplace, or spending money. Invoices
  and the price/stock switches are never yours, asked or not ("Live server").
- The machine's tools and caches come from `.claude/scripts/cloud-setup.sh` on `main` (the environment's setup box only downloads and runs it).
- No ssh, `/prod-sql` or `/prod-logs`: live is read through `live-check.yml`, real values with `bash canli-oku.sh` in the private
  repository (read-only; every query is a committed file under `canli-sorgular/`). The repository and its run logs are public, so no
  customer data, server address or secret goes into code, commits, branch names or logs.

## Live server
- Read-only, always: SQL inside `BEGIN READ ONLY … ROLLBACK` (`/prod-sql`), `docker inspect` and `docker logs`.
  Never restart, edit or write anything on the server.
- Never issue, send or cancel an invoice and never enable automatic issuing: each one goes out only after the owner approves it in the
  panel.
- Never flip the automatic price/stock switches or any other live write switch yourself; read the live value before you say it is on or
  off.
- A live check never sends to a marketplace or changes a price, stock or tag; what only a real write can prove is reported as "not yet
  seen on live".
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
  docs it points to (`OneDrive/Belgeler/Ravencia-API-Docs/` on the owner's computer) before the web. Trendyol: v2 services.
- Npgsql `timestamptz` accepts offset 0 only: `.ToUniversalTime()` before saving or querying.
- Hepsiburada writes Istanbul local times; its query times are Istanbul local too (`HepsiburadaJsonMapper.QueryTime`).
- Never infer a marketplace state from a missing field (no invoice link is not "not invoiced"); unknown stays unknown.
- Never say a marketplace refused or deleted something on the strength of one interim status; read the final one.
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
- `.app-shell.stitch-shell main :where(button…)` (`design-system.css`) sets `min-height: 44px`, 36 px from 769 px up
  (a few classes excluded; nothing outside `main`); reset it (`min-height: 0`) on compact controls.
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
- Never join UI text with " · ": use a badge, a second muted line, label: value or a comma.
- The order, return, invoice and product tables scroll sideways: do not squeeze their columns, no sticky columns. Check phone layouts at
  402x874; a phone request leaves desktop unchanged.
- Show a draft before a big screen change; a design `KARARLAR.md` lists as locked is not reopened.
- Dead CSS: remove only the dead selector from a list or `:not()`, never the whole rule, and compare computed styles on
  live before and after the ship.
