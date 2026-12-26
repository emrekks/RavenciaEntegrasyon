---
name: ship
description: Ships the current commit to live - pushes it to a codex/<topic> branch and has the Ship workflow validate it, queue for main, fast-forward main and watch the live images reach it, following that run to its end. Use after the change is committed and its local checks pass.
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

   With no topic the current branch name is used (a `codex/` prefix is added when missing).
   **One queue for `main`:** every ship waits its turn in the GitHub queue of the `Ship` workflow
   (`.github/ship/queue.sh`: `ship-queue/*` tickets, `ship-lock/*` lock refs), whether it starts here, from the cloud
   manager or from a `ship/<topic>` push, so two ships never race for `main`.
   **Default path:** the script runs `check:fast`, pushes `codex/<topic>`, dispatches `ship.yml`
   (`gh workflow run ship.yml --ref main -f topic=<topic> -f sha=<sha>`), finds that run and follows it to its end. The run
   queues for `main` at once while the commit's Validate runs (red: it stops), and **ships that wait together go as one
   train** (`.github/ship/train.sh`): the run that gets the lock takes up to `SHIP_TRAIN_MAX` (10) waiting runs along, one
   commit with `origin/main` and all of them is validated once on `codex/train-<time>-<run>-<round>` and pushed to `main` once, one Deploy
   ships them all, and every run taken along prints its own `pushed (train: …)` and `live:` lines without validating again.
   Alone (nobody waiting, a disbanded train, `SHIP_TRAIN=0`, which dispatches with `-f train=false`), it merges a moved
   `main` into the branch, validates the commit that goes to `main` with every check on a `codex/train-alone-*` branch, pushes
   `main` only when `main` is its ancestor, waits for Deploy and the live images. When it ends the script prints the
   run's result lines from its log (the lines below, without the log's time) and exits 0 only on `live:` or
   `live (deploy verified; …)`. Stopping the
   script does not stop the run: `gh run cancel <id>` does (nothing reaches `main` before Validate is green). This
   takes 15 to 60 minutes when other ships are queued.
   **Local fallback**, only when the dispatch is refused (gh cannot reach GitHub, no permission to dispatch) or with
   `SHIP_LOCAL=1`: the ship runs on this computer. It validates the commit, queues behind a lock shared by every worktree
   (`<git-common-dir>/ship.lock`, renewed every minute while its ship runs, taken over after 60 minutes without renewal),
   and the ship that holds it then takes the GitHub queue's lock too (a local ticket `<ms>-0-<n>` whose heartbeat ref
   `ship-beat/<ticket>/<epoch>` is renewed every minute; a Ship run counts it stale ten minutes after the last heartbeat)
   before it touches `main`. If `main` moved, it merges `origin/main` while holding both; the result passes every check on a
   `codex/train-alone-*` branch and is pushed. Use `SHIP_LOCAL=1` when a Ship run stopped on a conflict only in generated files: the local path
   generates them again (below).
   **Train (Ship run):** as the local train below, with GitHub refs instead of files: each run offers itself with
   `ship-train/<ticket>/want/<sha>/<topic>` and the train answers with `pushed/<sha>` or `solo/<reason>`. A ship whose own
   branch Validate is red is left behind or dropped; a conflict drops only that ship (it ships alone); a red train drops the
   ships whose own Validate is red and goes again, else it disbands and every ship goes on alone.
   **Train (local fallback):** while it waits, a ship stands in a queue beside the lock (`<git-common-dir>/ship.queue`, one entry per
   ship with its validated commit and a heartbeat). The ship that gets the lock takes the waiting ones along (at most
   `SHIP_TRAIN_MAX`, default 5, oldest first): one commit with `origin/main` and every ship's commit as parents (built
   with `git merge-tree`, nothing checked out) is validated once on its own `codex/train-<topic>-<time>` branch and
   pushed to `main` once, under the same rules (only when `main` is its ancestor, never before a green Validate, no
   force-push), so one deploy ships them all. A conflict, a red train Validate, a ship stopped before the push, a moved
   `main` or a failed push disbands the train: every ship then goes on alone exactly as without a train (a red train
   costs one Validate more than shipping alone). `SHIP_TRAIN=0` ships alone and is never taken along.
   The Validate run is found by the branch/sha filter and, when GitHub's filtered index lags, in the unfiltered run list by exact name, full sha and branch.
3. Read its result lines when it ends:
   - `ship run: <id> <url>`: the Ship run it follows (default path); `ship run step: <step>` while it runs (`Validate`,
     `Queue for main`, `Merge a moved main`, `Validate the release`, `Push main`, `Wait for Deploy`, `Live`). The result
     lines follow once the run ended. `not pushed: ship run <id> ended <conclusion>` / `not live yet: ship run <id> ended
     <conclusion> after the push`: the run ended without a line that explains it (cancelled, a step outside the scripts
     failed); its page says why. `not live yet: ship run <id> is still <status> after N min`: the run goes on in Actions
     (`gh run watch <id>`). `not pushed: ship run not found: …`: the dispatch was accepted but no run appeared in five
     minutes; look in Actions → Ship before shipping again (a late run still ships). `not shipped: secret(s) not set`:
     the `ship` environment lacks a secret; ship with `SHIP_LOCAL=1` until it is set.
   - `ship workflow unavailable: the dispatch was refused (…)`, then `local fallback: shipping from this computer, in the
     same GitHub queue`: the lines below come from the local path. `ship lock: held by this run` is the GitHub lock;
     `not pushed: the ship ticket could not be taken (GitHub API)`: GitHub refused the queue ref; nothing was pushed to
     `main` (the queue is never skipped). `waiting for Ship runs to finish before the GitHub queue: <ids>`: the local path
     first waits until no Ship run is queued or running (runs older than 350 min are left out). `not pushed: lost the ship
     lock (another ship took it)`: right before the push its GitHub lock ref was gone or unreadable; ship again. `ship lock
     heartbeat failing: …`: two heartbeats in a row could not be written; ten minutes after the last one a Ship run may
     take the lock.
   - Before every push (the branch, and again after a merge with main) the web's `npm run check:fast` runs (about two
     seconds: size, CSS counts, platform branches, release notes, api-types.ts, layout exceptions, test code in the
     source). `not pushed: check:fast failed (above)`: its failing checks are printed above the line and nothing was
     pushed; fix, commit, ship again. `check:fast skipped: no node_modules ...`: the checkout has no web packages
     (`bash .claude/scripts/link-web-deps.sh`); Validate still runs every check.
   - `validate=0` / `validate=1`: CI result; on failure the failing tests are printed. Fix, commit, ship again. A Ship run
     does not wait for a green branch Validate before it queues; it stops with `validate=1` as soon as it turns red.
   - `validate: the rest of run <id> is not waited for` (Ship run): the first job that makes the run red failed; the ship (or its train)
     stopped there and the rest of that run is cancelled. Only the jobs that had failed by then are named: another one may be red too.
   - `waiting for ship lock: <branch> <time>` (local lock) or `waiting for ship lock: Ship <topic> <time>` / `local ship
     <time>` (GitHub queue): another ship is ahead; nothing to do. `not pushed: waited N min for the ship lock; ship
     again`: the queue's time limit passed.
   - `train: codex/<this> codex/<other> …`: this ship holds the lock and takes the listed ships along (a Ship run prints it
     again when it rebuilds the train); then
     `train: sha=<sha> branch=codex/train-…` (the one commit for all of them), its `validate=` line and
     `pushed (train: …)` with `sha=` of that commit. The live wait below is for that commit.
   - `train: codex/<other> took this commit along`, `sha=<train commit>`, `pushed (train: …)`: another ship's train took
     this commit to `main`; this ship then waits for the live images of that commit and prints its own `live:` line.
   - `train: codex/<branch> is on main; its own validate run <id> cancelled` (Ship run): the train that carried the branch is on
     `main`, so the branch's own Validate, still waiting or running, was stopped. A `cancelled` Validate of a shipped commit is not
     a failure.
   - `train disbanded (<reason>): every ship goes on alone` (the ship that held the lock) or
     `train disbanded (<reason>): shipping alone` (a ship it took along): the reason is a conflict (`merging <sha>
     conflicts`), `the train failed Validate`, `<branch> stopped`, `main moved outside ship`, `the push to main failed`
     or `the ship that took it along stopped`. Each ship goes on as without a train; read its later lines as usual.
   - `train: the ship that took this one along stopped; waiting for the lock again`: that ship ended without an answer;
     this one queues again and may still go in another train.
   - Ship run only: `train: codex/<other> dropped (<reason>): it ships alone` (a conflict, its own Validate turned red, or `merging
     <sha> changes .github/workflows/<file>, which the ship token may not push`: merge `origin/main` into that branch by hand),
     `train: codex/<other> stopped; the train goes on without it` (its run ended), `train: codex/<other> left behind: its
     Validate is red`, `train: released …` (this ship stops on its own conflict or red Validate, or goes on alone; the others
     wait for the next train), `train: this ship's merge with main changes .github/workflows/<file>; it goes on alone` (GitHub's answer to
     that merge decides), `train: nobody left to take along; shipping alone`, `pushed (main already carries <sha>)`.
   - `deploy superseded: run <id> deploys <sha>, which carries <sha>`: no Deploy run names this commit (GitHub names a run after
     main's head when Validate ended, so the next push to main takes the name); the run of a later main commit that carries it is
     followed. `deploy: run <id> succeeded (the newer run <id> ended failure)`: an older run deployed it; the live check decides.
   - `main moved: merging origin/main` and a new `sha=`: the merge commit is what ships; it is validated again. A Ship
     run merges in a worktree of its own and pushes the merge to `codex/<topic>`: fetch and merge `origin/codex/<topic>`
     before you ship from that worktree again, else the push is refused (`push to codex/<topic> failed`).
   - `merge conflict only in generated files, generating them again: <files>`, then `merge finished, generated again:
     <files>`: the merge conflicted only in `openapi.v1.json`, `ServiceRegistrations.snapshot.txt` or `api-types.ts`;
     they were made again from the merged sources (the first two by their own test with its update switch, a build of
     the test project; `api-types.ts` by `generate-api-types.mjs`, also after a regenerated contract) and the merge is
     committed and validated as usual. `not pushed: generating <files> again failed`: the merge was aborted; resolve it
     by hand, re-test, ship again.
   - `pushed`: main now points at the commit. `not pushed: merge conflict with main` (a conflict in any other file; a
     Ship run names the files and stops on generated files too): resolve it, re-test, ship again. `not pushed: the merge with main changes
     .github/workflows/<file>, which the ship token may not push` (Ship run): merge `origin/main` into the branch yourself and ship
     again. `not pushed: GitHub refused the push to codex/<topic>; its answer is in the log` (Ship run): read GitHub's line in the run's
     log (a protected branch, a rule, a missing permission, a bad token); shipping again alone does not help. `not pushed: the push to codex/<topic>
     failed; its answer is in the log; ship again` (Ship run): no connection, an error on GitHub's side, a rate limit or a locked ref;
     ship again (after a few minutes for a rate limit).
     `not pushed: main moved outside ship`: someone pushed to main without this
     script; ship again. Never force-push.
   - `live: …`: the edge, api and worker images all run the commit, or (a web-only release, preceded by
     `web-only release: api/worker keep <rev>`) the edge runs it and every api and worker copy kept the one unchanged image.
     Without it the deploy has not finished. The host
     runs around the clock; if it was stopped by hand, `gh workflow run deploy.yml --ref main` ships main once it is up.
   - While waiting for the images the script also looks at the Deploy run of the commit:
     - `deploy rerun: run <id> requested (the SSH connection to the server never got through; nothing ran there)`:
       the run failed only because GitHub's runner could not reach the server (its step list shows the last job's step
       `SSH never connected` failed, read with `gh run view <id> --json jobs`, so nothing ran on the server) and the script reran it once with `gh run rerun <id> --failed`. Keep waiting for `live:`.
     - `deploy rerun: run <id> failed again (attempt N); not rerun again`: the single rerun failed too; it ends with
       `not live yet`. Look at `gh run view <id> --log-failed` and the server (`/prod-logs status`) before any manual rerun.
     - `deploy superseded: …` / `deploy cancelled: …` (Ship run): Deploy's own concurrency cancelled the run of this
       commit; a newer run that carries it is followed, else the ship ends `not live yet`.
     - `deploy rerun: run <id> left to the ship whose train took this commit along`: several ships wait for the same deploy
       run; only the ship that held the lock reruns it.
     - `deploy rerun: run <id> could not be requested`: `gh` refused the rerun (permission, expired token); it is not tried
       again. Rerun by hand with `gh run rerun <id> --failed` only if the run's step `SSH never connected` failed.
     - `deploy failed: run <id> is not an SSH connection failure; not rerun`: a migration rehearsal, health check or a
       session that dropped after login. Never rerun it blindly (the server's deploy may be running or must not run twice);
       read the log, fix forward, ship again. The script still waits for the images and ends with `not live yet`.
   - `live check failed: the read-only request exited with 255 (<class>)` (Ship run): one read of the live images failed;
     the class is ssh's error, never its text: `connection timed out`, `connection refused`, `no route to host`, `could not
     resolve` (the connection never reached the server), `host key verification failed`, `permission denied (publickey)`
     (the secrets `RAVENCIA_RO_KNOWN_HOSTS` / `RAVENCIA_RO_SSH_KEY` do not match the server) or `other`. Some GitHub runners
     never reach the host's port 22 while others do at the same minute (21 Dec 2026), so after 4 failed reads of the same class
     `live check: 4 reads in a row failed (<class>); this runner does not reach the server, the wait stops`.
   - `live (deploy verified; read-only check unreachable: <class>)` (Ship run): no read of the live images answered, but
     the Deploy run of the commit (or of a later commit that carries it) succeeded, and its server-side deploy and health check
     proved the release. It counts as live (exit 0); check the change on the live panel and, if the class is not a
     connection class, the secrets. `not live yet: no answer (read-only check unreachable: <class>)`: the same without a
     verified Deploy.
   - `not live yet: …`: the images never reached the commit within 40 minutes; the deploy failed or is still running.
4. Only after `live:` (or `live (deploy verified; …)`) check the change on the live panel (your own browser tab) before calling it done.

To stop a ship on the default path, cancel its run (`gh run cancel <id>`, the id is on the `ship run:` line); stopping
the background task only stops following it. On the local path, stop its background task; its exit gives the local lock and
the GitHub queue refs back. Nothing is pushed to `main` before Validate is green. A ship that is stopped while another
ship's train carries it disbands that train before its push (the train checks every heartbeat first); once the train is
pushed, its commit is on `main`.

The `Ship` workflow (`.github/workflows/ship.yml`) writes the same result lines to its log and summary; the cloud manager
dispatches it directly with `topic` (and `dry_run`, `train`) or pushes `ship/<topic>`. It stops on a conflict in generated
files; its queue, secrets and public-log rule are in `docs/CI-CD-DEPLOY.md` ("Buluttan yayın ve canlı denetim").
