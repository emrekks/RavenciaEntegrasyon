---
name: ship
description: Ships the current commit to live - pushes it to a codex/<topic> branch, waits for Validate, fast-forwards main and watches the live images reach it. Use after the change is committed and its local checks pass.
disable-model-invocation: true
argument-hint: "[codex branch topic, defaults to the current branch name]"
---

# Ship to live

Run from the worktree (or checkout) whose `HEAD` is the commit to ship. The working tree must be clean of your own
changes: commit first (English message, no attribution lines).

1. If `origin/main` moved since you branched, merge it (`git fetch origin && git merge --no-edit origin/main`) and run
   the affected tests again: other sessions commit to `main` all the time and a merge can break a test.
2. Start the script in the background from the worktree's own copy (the main checkout's copy can be old):

   ```bash
   bash "$(git rev-parse --show-toplevel)/.claude/skills/ship/ship.sh" <topic>
   ```

   With no topic the current branch name is used (a `codex/` prefix is added when missing). It validates the commit,
   then queues for `main` behind a lock shared by every worktree (`<git-common-dir>/ship.lock`, taken over after
   60 minutes), so only one ship moves `main` at a time. If `main` moved, it merges `origin/main` while holding the
   lock, validates that merge and pushes it. This takes 15 to 60 minutes when other ships are queued.
   **Train:** while it waits, a ship stands in a queue beside the lock (`<git-common-dir>/ship.queue`, one entry per
   ship with its validated commit and a heartbeat). The ship that gets the lock takes the waiting ones along (at most
   `SHIP_TRAIN_MAX`, default 5, oldest first): one commit with `origin/main` and every ship's commit as parents (built
   with `git merge-tree`, nothing checked out) is validated once on its own `codex/train-<topic>-<time>` branch and
   pushed to `main` once, under the same rules (only when `main` is its ancestor, never before a green Validate, no
   force-push), so one deploy ships them all. A conflict, a red train Validate, a ship stopped before the push, a moved
   `main` or a failed push disbands the train: every ship then goes on alone exactly as without a train (a red train
   costs one Validate more than shipping alone). `SHIP_TRAIN=0` ships alone and is never taken along.
   The Validate run is found by the branch/sha filter and, when GitHub's filtered index lags, in the unfiltered run list by exact name, full sha and branch.
3. Read its result lines when it ends:
   - Before every push (the branch, and again after a merge with main) the web's `npm run check:fast` runs (about two
     seconds: size, CSS counts, platform branches, release notes, api-types.ts, layout exceptions, test code in the
     source). `not pushed: check:fast failed (above)`: its failing checks are printed above the line and nothing was
     pushed; fix, commit, ship again. `check:fast skipped: no node_modules ...`: the checkout has no web packages
     (`bash .claude/scripts/link-web-deps.sh`); Validate still runs every check.
   - `validate=0` / `validate=1`: CI result; on failure the failing tests are printed. Fix, commit, ship again.
   - `waiting for ship lock: <branch> <time>`: another ship is ahead; nothing to do.
   - `train: codex/<this> codex/<other> …`: this ship holds the lock and takes the listed ships along; then
     `train: sha=<sha> branch=codex/train-…` (the one commit for all of them), its `validate=` line and
     `pushed (train: …)` with `sha=` of that commit. The live wait below is for that commit.
   - `train: codex/<other> took this commit along`, `sha=<train commit>`, `pushed (train: …)`: another ship's train took
     this commit to `main`; this ship then waits for the live images of that commit and prints its own `live:` line.
   - `train disbanded (<reason>): every ship goes on alone` (the ship that held the lock) or
     `train disbanded (<reason>): shipping alone` (a ship it took along): the reason is a conflict (`merging <sha>
     conflicts`), `the train failed Validate`, `<branch> stopped`, `main moved outside ship`, `the push to main failed`
     or `the ship that took it along stopped`. Each ship goes on as without a train; read its later lines as usual.
   - `train: the ship that took this one along stopped; waiting for the lock again`: that ship ended without an answer;
     this one queues again and may still go in another train.
   - `main moved: merging origin/main` and a new `sha=`: the merge commit is what ships; it is validated again.
   - `merge conflict only in generated files, generating them again: <files>`, then `merge finished, generated again:
     <files>`: the merge conflicted only in `openapi.v1.json`, `ServiceRegistrations.snapshot.txt` or `api-types.ts`;
     they were made again from the merged sources (the first two by their own test with its update switch, a build of
     the test project; `api-types.ts` by `generate-api-types.mjs`, also after a regenerated contract) and the merge is
     committed and validated as usual. `not pushed: generating <files> again failed`: the merge was aborted; resolve it
     by hand, re-test, ship again.
   - `pushed`: main now points at the commit. `not pushed: merge conflict with main` (a conflict in any other file):
     resolve it, re-test, ship again. `not pushed: main moved outside ship`: someone pushed to main without this
     script; ship again. Never force-push.
   - `live: …`: the edge, api and worker images all run the commit, or (a web-only release, preceded by
     `web-only release: api/worker keep <rev>`) the edge runs it and api/worker kept their unchanged image.
     Without it the deploy has not finished. The host
     runs around the clock; if it was stopped by hand, `gh workflow run deploy.yml --ref main` ships main once it is up.
   - While waiting for the images the script also looks at the Deploy run of the commit:
     - `deploy rerun: run <id> requested (the SSH connection to the server never got through; nothing ran there)`:
       the run failed only because GitHub's runner could not reach the server (its step list shows the last job's step
       `SSH never connected` failed, read with `gh run view <id> --json jobs`, so nothing ran on the server) and the script reran it once with `gh run rerun <id> --failed`. Keep waiting for `live:`.
     - `deploy rerun: run <id> failed again (attempt N); not rerun again`: the single rerun failed too; it ends with
       `not live yet`. Look at `gh run view <id> --log-failed` and the server (`/prod-logs status`) before any manual rerun.
     - `deploy rerun: run <id> left to the ship whose train took this commit along`: several ships wait for the same deploy
       run; only the ship that held the lock reruns it.
     - `deploy rerun: run <id> could not be requested`: `gh` refused the rerun (permission, expired token); it is not tried
       again. Rerun by hand with `gh run rerun <id> --failed` only if the run's step `SSH never connected` failed.
     - `deploy failed: run <id> is not an SSH connection failure; not rerun`: a migration rehearsal, health check or a
       session that dropped after login. Never rerun it blindly (the server's deploy may be running or must not run twice);
       read the log, fix forward, ship again. The script still waits for the images and ends with `not live yet`.
   - `not live yet: …`: the images never reached the commit within 40 minutes; the deploy failed or is still running.
4. Only after `live:` check the change on the live panel (your own browser tab) before calling it done.

To stop a running ship, stop its background task; nothing is pushed to `main` before Validate is green. A ship that is
stopped while another ship's train carries it disbands that train before its push (the train checks every heartbeat
first); once the train is pushed, its commit is on `main`.

The `Ship` workflow (`.github/workflows/ship.yml`) does the same on a GitHub runner, from `main`, and writes the same result
lines to its log and summary: dispatch it with `topic` (and `dry_run`) or push `ship/<topic>`. It has no train and stops on a
conflict in generated files; its queue, secrets and public-log rule are in `docs/CI-CD-DEPLOY.md` ("Buluttan yayın ve canlı
denetim"). This script stays the local way and the fallback.
